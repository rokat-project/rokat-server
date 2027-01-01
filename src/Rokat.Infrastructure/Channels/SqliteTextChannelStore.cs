using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Reads channel history and replay snapshots and delegates atomic message changes.</summary>
public sealed class SqliteTextChannelStore(
    RokatDbContext database,
    IChannelAuthorizationStore? authorization = null,
    Rokat.Application.Files.IVoiceMessageValidator? voiceValidator = null,
    TimeProvider? clock = null) : ITextChannelStore
{
    private readonly IChannelAuthorizationStore _authorization =
        authorization ?? new SqliteChannelAuthorizationStore(database);

    private SqliteTextMessageWriter Writer =>
        new(database, _authorization, voiceValidator, clock ?? TimeProvider.System);

    public async Task<IReadOnlyList<TextChannelRecord>> GetChannelsAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        if (!await database.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken)) return [];
        var (channels, _) = await ReadVisibleChannelsAsync(userId, false, cancellationToken);
        return channels;
    }

    public async Task<TextBootstrapRecord> GetBootstrapAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        // The HTTP bootstrap owns one snapshot for channels, settings, profile and policies.
        // Direct callers still own a local read transaction; never commit or dispose the caller's transaction.
        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.BeginReadSnapshotAsync(cancellationToken)
            : null;
        var (channels, permissionBatch) = await ReadVisibleChannelsAsync(userId, true, cancellationToken);
        var watermarks = channels
            .Where(x => (x.Type is TextChannelKind.Text or TextChannelKind.Forum || x.IsTemporary) && x.CanRead)
            .ToDictionary(x => x.Id, x => x.EventSequence);
        var serverPermissions = permissionBatch.GetServerPermissions(userId);
        var configuredStartId = await database.ServerSettings.AsNoTracking().Select(x => x.StartTextChannelId)
            .SingleOrDefaultAsync(cancellationToken);
        var startTextChannelId = channels.FirstOrDefault(x => x.Id == configuredStartId
                                                            && x is
                                                            { Type: TextChannelKind.Text, CanRead: true, ArchivedAt: null })?.Id;
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return new TextBootstrapRecord(channels, watermarks, serverPermissions, startTextChannelId,
            permissionBatch.EveryoneServerPermissions);
    }

    private sealed record ChannelSelection(Channel Channel, bool IsAnnouncement);

    private IQueryable<ChannelSelection> WithAnnouncement(IQueryable<Channel> channels) =>
        channels.Select(channel => new ChannelSelection(channel, database.NewsChannelSettings
            .Any(setting => setting.Id == 1 && setting.ChannelId == channel.Id)));

    private async Task<(List<TextChannelRecord> Channels, ChannelPermissionBatch Permissions)> ReadVisibleChannelsAsync(
        Guid userId, bool includeBootstrapPermissions, CancellationToken cancellationToken)
    {
        var channels = await WithAnnouncement(database.Channels.AsNoTracking()
            .Where(x => x.Type != ChannelType.ForumPost)
            .OrderBy(x => x.Position).ThenBy(x => x.Name)).ToListAsync(cancellationToken);
        var channelIds = channels.Select(x => x.Channel.Id).ToArray();
        var access = includeBootstrapPermissions
            ? await _authorization.GetBootstrapPermissionBatchAsync(userId, channelIds, cancellationToken)
            : await _authorization.GetEffectiveBatchAsync([userId], channelIds, cancellationToken);
        var visible = new List<TextChannelRecord>(channels.Count);
        foreach (var (channel, isAnnouncement) in channels)
        {
            var permissions = access.GetEffective(userId, channel.Id);
            if (!permissions.Has(ChannelPermission.ViewChannel)) continue;
            var record = TextChannelProjection.ForUser(channel, permissions) with { IsAnnouncement = isAnnouncement };
            visible.Add(includeBootstrapPermissions
                ? record with
                {
                    EveryonePermissions = access.GetEveryoneChannelPermissions(channel.Id),
                    CommonDeniedPermissions = permissions.CommonDeniedPermissions
                }
                : record);
        }

        return (visible, access);
    }

    public async Task<TextChannelRecord?> GetChannelAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return (await GetChannelsAsync(userId, [channelId], cancellationToken)).GetValueOrDefault(channelId);
    }

    public async Task<IReadOnlyDictionary<Guid, TextChannelRecord>> GetChannelsAsync(Guid userId,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        ArgumentNullException.ThrowIfNull(channelIds);
        var requestedIds = channelIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        var records = new Dictionary<Guid, TextChannelRecord>();
        if (requestedIds.Length == 0) return records;
        // Reuse the history/bootstrap caller's snapshot when present.
        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.BeginReadSnapshotAsync(cancellationToken)
            : null;
        var channels = new List<ChannelSelection>();
        foreach (var batch in requestedIds.Chunk(128))
            channels.AddRange(await WithAnnouncement(database.Channels.AsNoTracking()
                .Where(x => Enumerable.Contains(batch, x.Id))).ToArrayAsync(cancellationToken));
        var access = await _authorization.GetEffectiveBatchAsync([userId], requestedIds, cancellationToken);
        var activePosts = new Dictionary<Guid, bool>();
        var archivedParents = new HashSet<Guid>();
        var topicIds = channels.Select(x => x.Channel).Where(x => x.Type == ChannelType.ForumPost)
            .Select(x => x.Id).ToArray();
        foreach (var batch in topicIds.Chunk(128))
        {
            var rows = await database.ForumPosts.AsNoTracking()
                .Where(x => Enumerable.Contains(batch, x.Id) && x.ArchivedAt == null)
                .Select(x => new { x.Id, x.Locked }).ToArrayAsync(cancellationToken);
            foreach (var row in rows) activePosts[row.Id] = row.Locked;
        }

        var parentIds = channels.Select(x => x.Channel).Where(x => x is { Type: ChannelType.ForumPost, ParentId: not null })
            .Select(x => x.ParentId!.Value).Distinct().ToArray();
        foreach (var batch in parentIds.Chunk(128))
            archivedParents.UnionWith(await database.Channels.AsNoTracking()
                .Where(x => Enumerable.Contains(batch, x.Id) && x.ArchivedAt != null)
                .Select(x => x.Id).ToArrayAsync(cancellationToken));
        foreach (var (channel, isAnnouncement) in channels)
        {
            var permissions = access.GetEffective(userId, channel.Id);
            if (!permissions.Has(ChannelPermission.ViewChannel)) continue;
            var mapped = TextChannelProjection.ForUser(channel, permissions) with { IsAnnouncement = isAnnouncement };
            if (channel.Type == ChannelType.ForumPost)
                mapped = mapped with
                {
                    CanSend = mapped.CanSend && activePosts.TryGetValue(channel.Id, out var locked) &&
                              !(channel.ParentId is { } parent && archivedParents.Contains(parent)) &&
                              (!locked || permissions.Has(ChannelPermission.ManageForumPosts))
                };

            records[channel.Id] = mapped;
        }

        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return records;
    }

    public Task<TextHistoryPage> GetHistoryAsync(Guid userId, Guid channelId, long? before, int limit,
        CancellationToken cancellationToken = default)
    {
        return GetHistoryPageAsync(userId, channelId, before, null, limit, cancellationToken);
    }

    public Task<TextHistoryPage> GetNewerHistoryAsync(Guid userId, Guid channelId, long after, int limit,
        CancellationToken cancellationToken = default)
    {
        return after < 0
            ? throw new TextChannelException("MessageInvalid", "The history cursor is invalid.")
            : GetHistoryPageAsync(userId, channelId, null, after, limit, cancellationToken);
    }

    private async Task<TextHistoryPage> GetHistoryPageAsync(Guid userId, Guid channelId, long? before, long? after,
        int limit,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var (eventSequence, botReader) = await RequireReadableChannelAsync(userId, channelId, replay: false,
            cancellationToken);
        var query = database.Messages.AsNoTracking().Where(x => x.ChannelId == channelId);
        if (botReader) query = query.Where(x => x.Kind != MessageKind.AutoModAlert);
        if (before.HasValue) query = query.Where(x => x.Sequence < before.Value);
        if (after.HasValue) query = query.Where(x => x.Sequence > after.Value);
        var ordered = after.HasValue ? query.OrderBy(x => x.Sequence) : query.OrderByDescending(x => x.Sequence);
        var rows = await ordered.Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        if (!after.HasValue) rows.Reverse();
        var messages = await new SqliteTextMessageProjection(database, clock)
            .ProjectAsync(rows, userId, cancellationToken, reuseSnapshotSources: true, recipientIsBot: botReader);
        await transaction.CommitAsync(cancellationToken);
        return new TextHistoryPage(messages, hasMore,
            !after.HasValue && hasMore && messages.Count > 0 ? messages[0].Sequence : null,
            eventSequence, after.HasValue && hasMore && messages.Count > 0 ? messages[^1].Sequence : null);
    }

    public async Task<TextEventReplayPage> GetEventsAsync(Guid userId, Guid channelId, long after, int limit,
        CancellationToken cancellationToken = default)
    {
        EnsureUser(userId);
        if (after < 0) throw new TextChannelException("MessageInvalid", "The event cursor is invalid.");
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var (eventSequence, botReader) = await RequireReadableChannelAsync(userId, channelId, replay: true,
            cancellationToken);

        if (after > eventSequence)
            throw new TextChannelException("SnapshotRequired", "The event cursor is ahead of the channel.");

        var rows = await database.EventLog.AsNoTracking()
            .Where(x => x.ScopeId == channelId && x.ScopeSequence > after)
            .OrderBy(x => x.ScopeSequence)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (rows.Where((entry, index) => entry.ScopeSequence != after + index + 1).Any() ||
            !hasMore && after + rows.Count != eventSequence)
            throw new TextChannelException("SnapshotRequired", "The retained event history has a gap.");
        if (hasMore) rows.RemoveAt(rows.Count - 1);
        // A reconnect may replay hundreds of events, including several for the same message.
        // Project their current state together rather than repeating all joins for every event.
        var messageIds = rows.Select(entry => entry.MessageId).OfType<Guid>().Distinct().ToArray();
        var messageRows = messageIds.Length == 0
            ? []
            : await database.Messages.AsNoTracking()
                .Where(item => Enumerable.Contains(messageIds, item.Id))
                .ToListAsync(cancellationToken);
        var projectedMessages = (await new SqliteTextMessageProjection(database, clock)
            .ProjectAsync(messageRows, userId, cancellationToken, reuseSnapshotSources: true, recipientIsBot: botReader))
            .ToDictionary(message => message.MessageId);
        var events = new List<TextChannelEventRecord>(rows.Count);
        var activities = await ForumActivityPayload.ReadBatchAsync(database, rows, cancellationToken);
        foreach (var entry in rows)
        {
            var message = entry.MessageId is { } messageId ? projectedMessages.GetValueOrDefault(messageId) : null;
            events.Add(MapEvent(entry, message, activities.GetValueOrDefault(entry.EventId)));
        }

        var eventArray = botReader
            ? events.Where(e => (e.Message is null || e.Message.Kind == Contracts.Channels.MessageKind.Text) &&
                                e.Type is ChannelEventType.MessageCreated or
                                    ChannelEventType.MessageEdited or ChannelEventType.MessageDeleted
                                    or ChannelEventType.ReactionAdded or
                                    ChannelEventType.ReactionRemoved or ChannelEventType.ChannelChanged
                                    or ChannelEventType.PermissionChanged)
                .ToArray()
            : events.ToArray();
        var result = new TextEventReplayPage(eventArray, hasMore,
            hasMore && rows.Count > 0 ? rows[^1].ScopeSequence : null, eventSequence);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<(long EventSequence, bool BotReader)> RequireReadableChannelAsync(Guid userId,
        Guid channelId, bool replay, CancellationToken cancellationToken)
    {
        var channel = await database.Channels.AsNoTracking()
            .Where(item => item.Id == channelId)
            .Select(item => new
            {
                item.Type,
                item.IsTemporary,
                item.EventSequence,
                BotReader = database.Users.Any(user => user.Id == userId && user.BotInstallationId != null)
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (channel is null) throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        var access = await _authorization.GetEffectiveAsync(userId, channelId, cancellationToken);
        if (!access.Has(ChannelPermission.ViewChannel))
            throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        if (!access.CanRead || (!channel.IsTemporary && channel.Type is not (ChannelType.Text or ChannelType.ForumPost) &&
                               !(replay && channel.Type == ChannelType.Forum)))
            throw new TextChannelException("Forbidden", "The channel cannot be read.");
        return (channel.EventSequence, channel.BotReader);
    }

    public Task<StoredMessageMutationResult> SendMessageAsync(SessionPrincipal actor, Guid channelId, Guid clientMessageId,
        MessageSubmission submission, string originalContentHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(submission);
        return Writer.SendAsync(actor, channelId, clientMessageId, submission, originalContentHash, cancellationToken);
    }

    public Task<StoredMessageMutationResult> EditMessageAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        long expectedVersion, string content,
        IReadOnlyList<Guid>? removedAttachmentIds = null, CancellationToken cancellationToken = default)
    {
        return Writer.MutateAsync(actor, requestId, channelId, messageId, expectedVersion, content, false,
            cancellationToken,
            removedAttachmentIds);
    }

    public Task<StoredMessageMutationResult> DeleteMessageAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        long expectedVersion, bool moderator, CancellationToken cancellationToken = default)
    {
        return Writer.MutateAsync(actor, requestId, channelId, messageId, expectedVersion, null, moderator,
            cancellationToken);
    }

    internal static TextChannelEventRecord MapEvent(EventLog entry, TextMessageRecord? message,
        ForumActivityPayload? activity)
    {
        var currentMessageDeleted = message?.IsDeleted == true;
        switch (entry.Type)
        {
            case ChannelEventType.ForumChanged:
                {
                    var snapshot = message ?? activity?.Message;
                    if (currentMessageDeleted && snapshot is not null)
                        snapshot = Tombstone(snapshot);
                    return new TextChannelEventRecord(entry.EventId, entry.ScopeId, entry.ScopeSequence, entry.Type, snapshot,
                        ForumPostId: activity?.PostId, ForumPostDeleted: activity?.PostDeleted == true)
                    {
                        ForumMessageMentions = activity?.CurrentMentions
                    };
                }

            case ChannelEventType.PollChanged or ChannelEventType.PinsChanged:
                return new TextChannelEventRecord(entry.EventId, entry.ScopeId, entry.ScopeSequence, entry.Type, null,
                    RelatedMessageId: entry.MessageId);
            case ChannelEventType.ReactionAdded or ChannelEventType.ReactionRemoved:
                {
                    var reaction = string.IsNullOrWhiteSpace(entry.Payload)
                        ? null
                        : JsonSerializer.Deserialize<ReactionEventRecord>(entry.Payload);
                    return new TextChannelEventRecord(entry.EventId, entry.ScopeId, entry.ScopeSequence, entry.Type, null,
                        Reaction: reaction);
                }

            case ChannelEventType.MessageCreated or ChannelEventType.MessageEdited
                or ChannelEventType.MessageDeleted:
                {
                    var current = message;
                    if (!string.IsNullOrWhiteSpace(entry.Payload))
                        try
                        {
                            var snapshot = JsonSerializer.Deserialize<TextMessageRecord>(entry.Payload);
                            if (snapshot is not null)
                                message = snapshot with
                                {
                                    ReplyPreview = current?.ReplyPreview,
                                    Reactions = current?.Reactions,
                                    Poll = current?.Poll,
                                    AuthorAvatarVersion = current?.AuthorAvatarVersion ?? snapshot.AuthorAvatarVersion,
                                    AuthorDisplayName = current?.AuthorDisplayName ?? snapshot.AuthorDisplayName,
                                    IsBot = current?.IsBot ?? snapshot.IsBot
                                };
                        }
                        catch (JsonException exception)
                        {
                            System.Diagnostics.Trace.TraceWarning("Unable to read message event payload {0}: {1}",
                                entry.EventId, exception.Message);
                        }

                    // Historical create/edit payloads may contain the old content after a later delete.
                    // The current row is authoritative for retention and must always win for tombstones.
                    if (message is not null && currentMessageDeleted)
                        message = Tombstone(message);
                    return new TextChannelEventRecord(entry.EventId, entry.ScopeId, entry.ScopeSequence, entry.Type, message);
                }
            case ChannelEventType.ChannelChanged or ChannelEventType.PermissionChanged:
                break;
        }

        var channelPayload = ReadChannelPayload(entry);
        return new TextChannelEventRecord(entry.EventId, entry.ScopeId, entry.ScopeSequence, entry.Type, null,
            channelPayload?.Channel, channelPayload?.PermissionRevision);
    }

    private static TextChannelEventPayload? ReadChannelPayload(EventLog entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Payload)) return null;
        try
        {
            return JsonSerializer.Deserialize<TextChannelEventPayload>(entry.Payload);
        }
        catch (JsonException exception)
        {
            System.Diagnostics.Trace.TraceWarning("Unable to read channel event payload {0}: {1}", entry.EventId,
                exception.Message);
            return null;
        }
    }

    private static TextMessageRecord Tombstone(TextMessageRecord message) => message with
    {
        Content = null,
        IsDeleted = true,
        Reactions = [],
        Attachments = null,
        Poll = null,
        Voice = null,
        MentionedProfileIds = null,
        ProfileMentions = null,
        BotContent = null
    };

    internal static TextMessageRecord MapMessage(Message message, string displayName)
    {
        return new TextMessageRecord(
            message.Id, message.ChannelId, message.Sequence, message.AuthorId, displayName,
            message.IsDeleted ? null : message.Content, message.OriginalContentHash, message.CreatedAt,
            message.EditedAt, message.Version, message.IsDeleted, message.ClientMessageId, message.ReplyToMessageId,
            Kind: (Rokat.Contracts.Channels.MessageKind)message.Kind,
            Voice: message is { IsDeleted: false, VoiceDurationMilliseconds: { } duration }
                ? new VoiceMessageDto(duration)
                : null,
            MentionedProfileIds: !message.IsDeleted &&
                                 JsonSerializer.Deserialize<Guid[]>(message.MentionedProfileIdsJson) is
                                 { Length: > 0 } ids
                ? ids
                : null,
            UseMarkdown: message.UseMarkdown,
            HasRemovedAttachments: message.HasRemovedAttachments,
            AutoModEventId: message.AutoModEventId,
            BotContent: message is { IsDeleted: false, BotContentJson: { } rich }
                ? JsonSerializer.Deserialize<BotMessageContentDto>(rich, JsonSerializerOptions.Web)
                : null,
            BotInstallationId: message.BotInstallationId, BotSourceId: message.BotSourceId,
            ComponentRevision: message.ComponentRevision)
        {
            ProfileMentions = !message.IsDeleted && message.ProfileMentionsJson != "[]"
                ? JsonSerializer.Deserialize<MessageProfileMentionDto[]>(message.ProfileMentionsJson)
                : null
        };
    }

    internal static void EnsureUser(Guid userId)
    {
        if (userId == Guid.Empty) throw new TextChannelException("Forbidden", "An authenticated user is required.");
    }
}
