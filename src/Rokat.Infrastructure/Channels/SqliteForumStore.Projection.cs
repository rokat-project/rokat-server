using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using DMessageKind = Rokat.Domain.Channels.MessageKind;
using DPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Infrastructure.Channels;

public sealed partial class SqliteForumStore
{
    private async Task<ForumPostDto> ProjectAsync(Guid userId, ForumPost post, CancellationToken ct)
    {
        return (await ProjectAsync(userId, [post], ct))[0];
    }

    private async Task<IReadOnlyList<ForumPostDto>> ProjectAsync(Guid userId, List<ForumPost> posts,
        CancellationToken ct, IReadOnlyDictionary<Guid, int>? replyCounts = null)
    {
        if (posts.Count == 0) return [];
        var ids = posts.Select(post => post.Id).ToArray();
        var channels = await database.Channels.AsNoTracking().Where(channel => ids.Contains(channel.Id))
            .ToDictionaryAsync(channel => channel.Id, ct);
        var access = await authorization.GetEffectiveBatchAsync([userId], ids, ct);
        if (posts.Any(post => !access.GetEffective(userId, post.Id).Has(Read)))
            throw new TextChannelException("Forbidden", "The topic cannot be read.");

        var customIds = posts.Select(post => post.ThumbnailAttachmentId).OfType<Guid>().Distinct().ToArray();
        var customSources = await (from attachment in database.MessageAttachments.AsNoTracking()
                                   where customIds.Contains(attachment.AttachmentId)
                                   join message in database.Messages.AsNoTracking().Where(message => !message.IsDeleted)
                                       on attachment.MessageId equals message.Id
                                   select new { attachment.AttachmentId, MessageId = message.Id })
            .ToDictionaryAsync(row => row.AttachmentId, row => row.MessageId, ct);
        var firstIds = posts.Select(post => post.FirstMessageId).ToArray();
        var messageIds = firstIds.Concat(customSources.Values).Distinct().ToArray();
        var messages = await database.Messages.AsNoTracking().Where(message => messageIds.Contains(message.Id))
            .ToListAsync(ct);
        var projected = (await new SqliteTextMessageProjection(database, _clock).ProjectAsync(messages, userId, ct))
            .ToDictionary(message => message.MessageId);
        var counts = replyCounts ?? await database.Messages.AsNoTracking()
            .Where(message => ids.Contains(message.ChannelId) && !firstIds.Contains(message.Id) && !message.IsDeleted)
            .GroupBy(message => message.ChannelId)
            .Select(group => new { Id = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Id, row => row.Count, ct);
        // Scalar projection avoids reusing a tracked parent's possibly older archive state.
        var parentIds = posts.Select(post => post.ForumId).Distinct().ToArray();
        var archivedForums = await database.Channels.AsNoTracking().Where(channel => parentIds.Contains(channel.Id))
            .Select(channel => new { channel.Id, Archived = channel.ArchivedAt != null })
            .ToDictionaryAsync(channel => channel.Id, channel => channel.Archived, ct);
        var participants = await ParticipantsAsync(posts, ct);

        return (ForumPostDto[])[.. posts.Select(post =>
        {
            var channel = channels[post.Id];
            var permissions = access.GetEffective(userId, post.Id);
            var forumArchived = archivedForums[post.ForumId];
            var first = projected.GetValueOrDefault(post.FirstMessageId);
            var scope = new ChannelSummary(post.Id, post.Title, Contracts.Channels.ChannelType.ForumPost, post.ForumId,
                channel.Position, forumArchived || post.Locked, channel.Version, true,
                !forumArchived && post.AllowsReplyFrom(permissions.Permissions) &&
                permissions.Has(DPermission.SendForumReplies),
                Permissions: (Contracts.Channels.ChannelPermission)(long)permissions.Permissions);
            var thumbnail = post.ThumbnailAttachmentId;
            if (thumbnail.HasValue && !customSources.ContainsKey(thumbnail.Value)) thumbnail = null;
            thumbnail ??= first?.IsDeleted == false
                ? first.Attachments?.FirstOrDefault(attachment => !attachment.IsUnavailable &&
                    FileContentKinds.CanUseAsThumbnail(attachment.DisplayName, attachment.ContentType))?.AttachmentId
                : null;
            var thumbnailDto = thumbnail is { } attachmentId && permissions.Has(DPermission.AttachFiles)
                ? ResolveThumbnail(attachmentId, post.FirstMessageId)
                : null;

            return new ForumPostDto(post.Id, post.ForumId, post.AuthorId, post.Title, post.CreatedAt,
                post.LastActivityAt, post.Version, post.FirstMessageId, post.AutoArchiveMinutes, post.ArchivedAt,
                post.Locked, post.IsPinned, counts.GetValueOrDefault(post.Id), scope,
                first is null ? null : MessageContractMapper.ToContract(first),
                thumbnailDto is null ? null : thumbnail, thumbnailDto,
                post.Tags, participants[post.Id], post.ViewCount)
            {
                HasCustomThumbnail = thumbnailDto is not null && thumbnail == post.ThumbnailAttachmentId
            };
        })];

        FileAttachmentDto? ResolveThumbnail(Guid attachmentId, Guid firstMessageId)
        {
            var sourceId = customSources.GetValueOrDefault(attachmentId, firstMessageId);
            if (projected.GetValueOrDefault(sourceId) is not { IsDeleted: false } source) return null;
            var picture = source.Attachments?.FirstOrDefault(attachment =>
                attachment.AttachmentId == attachmentId && !attachment.IsUnavailable);
            return picture is null || !FileContentKinds.CanUseAsThumbnail(picture.DisplayName, picture.ContentType)
                ? null
                : new FileAttachmentDto(picture.FileId, picture.DisplayName, picture.Size, picture.ContentType,
                    picture.AttachmentId, false, picture.PreviewWidth, picture.PreviewHeight, picture.IsAnimated);
        }
    }

    private async Task<Dictionary<Guid, IReadOnlyList<ForumParticipantDto>>> ParticipantsAsync(
        IReadOnlyList<ForumPost> posts, CancellationToken ct)
    {
        var authors = new List<ParticipantIdentity>();
        foreach (var batch in posts.Select(post => post.Id).Chunk(128))
        {
            // Rank in SQL so each topic contributes at most four rows, even with a large history.
            // Only generated parameter names enter the SQL; all identities remain provider parameters.
            await using var command = database.Database.GetDbConnection().CreateCommand();
            var parameters = batch.Select((id, index) =>
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@post" + index;
                parameter.Value = id;
                return parameter;
            }).ToArray();
            var names = string.Join(", ", parameters.Select(parameter => parameter.ParameterName));
            var sql = $"""
                       SELECT ranked.`ChannelId`, ranked.`UserId`
                       FROM (
                           SELECT m.`ChannelId`, m.`AuthorId` AS `UserId`,
                                  ROW_NUMBER() OVER (PARTITION BY m.`ChannelId`
                                      ORDER BY COUNT(*) DESC, MAX(m.`Sequence`) DESC, m.`AuthorId`) AS `Position`
                           FROM `Messages` m
                           JOIN `ForumPosts` p ON p.`Id` = m.`ChannelId`
                           WHERE m.`ChannelId` IN ({names}) AND m.`AuthorId` <> p.`AuthorId`
                                 AND NOT m.`IsDeleted` AND m.`Kind` <> {(int)DMessageKind.AutoModAlert}
                           GROUP BY m.`ChannelId`, m.`AuthorId`
                       ) ranked
                       WHERE ranked.`Position` <= 4
                       ORDER BY ranked.`ChannelId`, ranked.`Position`
                       """;
            authors.AddRange(await database.Database
                .SqlQueryRaw<ParticipantIdentity>(sql, [.. parameters])
                .ToArrayAsync(ct));
        }

        var ids = posts.Select(post => post.AuthorId).Concat(authors.Select(author => author.UserId)).Distinct()
            .ToArray();
        var profiles = await database.Users.AsNoTracking().Where(user => ids.Contains(user.Id))
            .Select(user => new
            {
                user.Id,
                user.DisplayName,
                user.AvatarVersion,
                HasAvatar = user.AvatarStorageKey != null,
                user.AvatarCropJson,
                user.ProfileVersion
            }).ToDictionaryAsync(user => user.Id, ct);
        var byPost = authors.ToLookup(author => author.ChannelId, author => author.UserId);
        return posts.ToDictionary(post => post.Id, IReadOnlyList<ForumParticipantDto> (post) =>
            (ForumParticipantDto[])[.. new[] { post.AuthorId }.Concat(byPost[post.Id]).Select(id =>
            {
                if (!profiles.TryGetValue(id, out var profile))
                    return new ForumParticipantDto(id, string.Empty, 0, false);
                return new ForumParticipantDto(profile.Id, profile.DisplayName, profile.AvatarVersion,
                    profile.HasAvatar,
                    profile.AvatarCropJson is null
                        ? null
                        : JsonSerializer.Deserialize<ProfileCropDto>(profile.AvatarCropJson),
                    profile.ProfileVersion);
            })]);
    }

    private sealed record ParticipantIdentity(Guid ChannelId, Guid UserId);
}
