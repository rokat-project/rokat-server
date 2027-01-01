using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Scans bounded authorized history pages with Unicode matching and a resumable keyset position.</summary>
public sealed class SqliteMessageSearchStore(RokatDbContext database, ITextChannelStore channels)
    : IMessageSearchStore
{
    public const int ScanRowLimit = 512;
    private static readonly TimeSpan ScanTimeBudget = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RequestTimeLimit = TimeSpan.FromSeconds(2);

    public Task<MessageSearchPage> SearchAsync(Guid userId, string query, MessageSearchPosition? position,
        CancellationToken cancellationToken = default)
    {
        return SearchCoreAsync(userId, null, query, position, cancellationToken);
    }

    public Task<MessageSearchPage> SearchInForumAsync(Guid userId, Guid forumId, string query,
        MessageSearchPosition? position,
        CancellationToken cancellationToken = default)
    {
        return SearchCoreAsync(userId, forumId, query, position, cancellationToken);
    }

    private async Task<MessageSearchPage> SearchCoreAsync(Guid userId, Guid? forumId, string query,
        MessageSearchPosition? position,
        CancellationToken cancellationToken)
    {
        var matches = new List<MessageSearchRecord>(MessageSearchService.PageSize);
        var last = position;
        var scanned = 0;
        var started = Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeLimit);
        try
        {
            await using var transaction = await database.BeginReadSnapshotAsync(deadline.Token);
            Guid[] ids;
            Guid[] forums;
            if (forumId is { } id)
            {
                if (await channels.GetChannelAsync(userId, id, deadline.Token) is not
                    { Type: TextChannelKind.Forum, CanRead: true })
                    return new MessageSearchPage([], null, true);
                ids = [];
                forums = [id];
            }
            else
            {
                var allChannels = await channels.GetChannelsAsync(userId, deadline.Token);
                ids = [.. allChannels.Where(channel => channel.CanRead &&
                                                   (channel.Type == TextChannelKind.Text || channel.IsTemporary))
                    .Select(channel => channel.Id)];
                forums = [.. allChannels.Where(channel => channel is { Type: TextChannelKind.Forum, CanRead: true })
                    .Select(channel => channel.Id)];
                if (ids.Length == 0 && forums.Length == 0) return new MessageSearchPage([], null, true);
            }

            IQueryable<Message> messages = database.Messages;
            if (position is not null)
                // Compare the native GUID storage order used by ORDER BY in both providers.
                // Parameters retain provider mappings; Guid.CompareTo is not required in LINQ.
                messages = database.Messages.FromSql($"""
                                                      SELECT * FROM `Messages`
                                                      WHERE `CreatedAt` < {position.CreatedAtMilliseconds}
                                                         OR (`CreatedAt` = {position.CreatedAtMilliseconds} AND `Id` < {position.MessageId})
                                                      """);

            // Poll options and file attachments belong to different message kinds.
            // Stream them in one query so the scan can stop as soon as a page fills.
            var candidates = messages.AsNoTracking().AsSingleQuery()
                .Where(message => !message.IsDeleted && message.Kind != MessageKind.Voice &&
                                  (ids.Contains(message.ChannelId) || database.ForumPosts.Any(post =>
                                      post.Id == message.ChannelId && forums.Contains(post.ForumId))))
                .Join(database.Users.AsNoTracking(), message => message.AuthorId, user => user.Id,
                    (message, user) => new { Message = message, Author = user.DisplayName })
                .Join(database.Channels.AsNoTracking(), row => row.Message.ChannelId, channel => channel.Id,
                    (row, channel) => new
                    {
                        row.Message,
                        row.Author,
                        ChannelName = channel.Name,
                        IsArchived = channel.ArchivedAt != null || channel.Type == ChannelType.ForumPost &&
                            database.ForumPosts.Any(post => post.Id == channel.Id &&
                                (post.ArchivedAt != null || database.Channels.Any(parent =>
                                    parent.Id == post.ForumId && parent.ArchivedAt != null))),
                        ForumId = channel.Type == ChannelType.ForumPost ? channel.ParentId : null
                    })
                .OrderByDescending(row => row.Message.CreatedAt).ThenByDescending(row => row.Message.Id)
                .Take(ScanRowLimit)
                .Select(row => new
                {
                    row.Message.Id,
                    row.Message.ChannelId,
                    row.Message.Content,
                    row.Message.UseMarkdown,
                    row.Message.Kind,
                    row.Message.CreatedAt,
                    row.Author,
                    row.ChannelName,
                    row.ForumId,
                    row.IsArchived,
                    Options = database.PollOptions.Where(option => option.MessageId == row.Message.Id)
                        .OrderBy(option => option.Position).Select(option => option.Text).ToArray(),
                    FileNames = database.MessageAttachments.Where(file => file.MessageId == row.Message.Id)
                        .OrderBy(file => file.Position).Select(file => file.DisplayName).ToArray()
                });
            await foreach (var row in candidates.AsAsyncEnumerable().WithCancellation(deadline.Token))
            {
                scanned++;
                last = new MessageSearchPosition(row.CreatedAt.ToUnixTimeMilliseconds(), row.Id);
                // One hit per message, preferring the caption or question over the first matching item.
                var preview = MessageSearchExcerpt.Match(row.Content, query, row.UseMarkdown && row.Kind == MessageKind.Text)
                              ?? row.Options.FirstOrDefault(option => option.Contains(query, StringComparison.OrdinalIgnoreCase))
                              ?? row.FileNames.FirstOrDefault(name => name.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (preview is not null)
                    matches.Add(new MessageSearchRecord(row.Id, row.ChannelId, row.ChannelName, row.Author, preview,
                        row.CreatedAt, row.ForumId, row.IsArchived, row.FileNames.Length > 0));

                if (matches.Count == MessageSearchService.PageSize || scanned == ScanRowLimit ||
                    Stopwatch.GetElapsedTime(started) >= ScanTimeBudget)
                    return Continue(matches, last,
                        query, forumId);
            }

            await transaction.CommitAsync(deadline.Token);
            return new MessageSearchPage(matches, null, true);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested &&
                                                           deadline.IsCancellationRequested)
        {
            if (last is null || last == position)
                throw new TimeoutException("Message search could not make progress within its deadline.", exception);
            return Continue(matches, last, query, forumId);
        }
    }

    private static MessageSearchPage Continue(IReadOnlyList<MessageSearchRecord> matches,
        MessageSearchPosition position, string query, Guid? forumId)
    {
        return new MessageSearchPage(matches, MessageSearchCursor.Encode(position, query, forumId), false);
    }
}
