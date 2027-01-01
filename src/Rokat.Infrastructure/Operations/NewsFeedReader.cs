using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;
using C = Rokat.Contracts;

namespace Rokat.Infrastructure.Operations;

/// <summary>Pages durable news and resolves current content under the reader's channel permissions.</summary>
public sealed class NewsFeedReader(
    RokatDbContext database,
    IChannelAuthorizationStore authorization)
{
    private const int PageSize = 50;
    public async Task<C.ServerNewsPageDto> ReadAsync(Guid userId, long? before, CancellationToken cancellationToken)
    {
        await using var snapshot = await database.BeginReadSnapshotAsync(cancellationToken);
        var selection = await database.NewsChannelSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (selection?.ChannelId is not { } channelId) return new C.ServerNewsPageDto([], null);
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == channelId && item.Type == ChannelType.Text, cancellationToken);
        if (channel is null) return new C.ServerNewsPageDto([], null);
        var permissions = await authorization.GetEffectiveBatchAsync([userId], [channelId], cancellationToken);
        if (!permissions.GetEffective(userId, channelId).Has(ChannelPermission.ViewChannel))
            return new C.ServerNewsPageDto([], null);

        var query = from entry in database.NewsActivities.AsNoTracking()
                    join message in database.Messages.AsNoTracking() on entry.MessageId equals message.Id
                    where entry.ChannelId == channelId && entry.SelectionId == selection.SelectionId &&
                          message.ChannelId == channelId && !message.IsDeleted
                    select new { Entry = entry, Message = message };
        if (before is { } cursor) query = query.Where(row => row.Entry.Id < cursor);
        var rows = await query.OrderByDescending(row => row.Entry.Id).Take(PageSize + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > PageSize;
        if (hasMore) rows.RemoveAt(PageSize);
        var messageIds = rows.Select(row => row.Message.Id).ToArray();
        var authorIds = rows.Select(row => row.Message.AuthorId).Distinct().ToArray();
        var attachments = await database.MessageAttachments.AsNoTracking()
            .Where(item => messageIds.Contains(item.MessageId))
            .Join(database.FileObjects.AsNoTracking(), item => item.FileId, file => file.FileId,
                (item, file) => new { Item = item, File = file })
            .OrderBy(row => row.Item.Position).ToListAsync(cancellationToken);
        var attachmentLookup = attachments.ToLookup(row => row.Item.MessageId);
        var authors = await database.Users.AsNoTracking().Where(user => authorIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.DisplayName, cancellationToken);
        var items = rows.Select(row =>
        {
            var files = attachmentLookup[row.Message.Id].Select(x => new FileAttachmentDto(
                x.File.FileId, x.Item.DisplayName, x.File.Size, x.Item.ContentType,
                x.Item.AttachmentId, x.File.State != FileObjectState.Ready,
                x.File.PreviewWidth, x.File.PreviewHeight, x.File.IsAnimated)).ToArray();
            return new C.ServerNewsDto(row.Entry.Id, C.ServerNewsKind.ChannelPost, row.Entry.OccurredAtUtc,
                channelId, row.Message.Id, channel.Name, authors.GetValueOrDefault(row.Message.AuthorId),
                Preview(row.Message.Content), files.Length == 0 ? null : files);
        }).ToArray();
        return new C.ServerNewsPageDto(items, hasMore ? rows[^1].Entry.Id : null);
    }

    private static string Preview(string content)
    {
        const int limit = 500;
        if (content.Length <= limit) return content;
        var end = char.IsHighSurrogate(content[limit - 1]) ? limit - 1 : limit;
        return content[..end] + "…";
    }
}
