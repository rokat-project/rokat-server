using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Moderation;

namespace Rokat.Infrastructure.Bots;

/// <summary>Commits typed initial and subsequent results with their public message projection or isolated private storage.</summary>
public sealed partial class EfBotInteractionService
{
    private async Task<BotMessageDto> ResultDtoAsync(BotInteractionResult result, CancellationToken ct)
    {
        return new BotMessageDto(
            result.Id,
            result.InteractionId, result.IsPublic ? "Public" : "Private",
            result.Deleted
                ? new BotMessageContentDto()
                : JsonSerializer.Deserialize<BotMessageContentDto>(result.MessageJson, Json)!,
            result.Version, result.CreatedAt, result.PublicMessageId, result.Deleted,
            result.Deleted
                ? []
                : (await database.BotResultAttachments.AsNoTracking().Where(x => x.ResultId == result.Id)
                    .OrderBy(x => x.Position).ToArrayAsync(ct))
                .Select(x => new FileAttachmentDto(x.FileId, x.Name, x.Size, x.ContentType)).ToArray());
    }

    private async Task<BotInteractionResult> CreateResultAsync(BotInstallation installation, BotInteraction interaction,
        Guid requestId, BotMessageContentDto content, CancellationToken ct, Guid? replyToMessageId = null)
    {
        var resultId = Guid.NewGuid();
        if (!interaction.IsPublic) throw new InvalidOperationException("Private results use volatile storage.");
        var publicId = Guid.NewGuid();
        var result = new BotInteractionResult(resultId, interaction.Id, installation.Id, interaction.ChannelId,
            interaction.UserId, interaction.IsPublic, JsonSerializer.Serialize(content, Json),
            clock.GetUtcNow(), publicId);
        result.SetOperationContext(interaction.OperationId);
        database.BotInteractionResults.Add(result);
        await PublishRichResultAsync(installation, interaction.ChannelId, result, requestId, content, publicId, ct,
            replyToMessageId);
        return result;
    }

    private async Task PublishRichResultAsync(BotInstallation installation, Guid channelId,
        BotInteractionResult result, Guid requestId, BotMessageContentDto content, Guid messageId, CancellationToken ct,
        Guid? replyToMessageId = null)
    {
        var channel = await database.Channels.SingleAsync(x => x.Id == channelId, ct);
        var summary = BotContentValidation.Summary(content);
        var hash = Hash(result.MessageJson);
        var permissions = await authorization.GetEffectiveAsync(installation.BotProfileId, channel.Id, ct);
        if (!permissions.Has(channel.Type == ChannelType.ForumPost
                ? ChannelPermission.SendForumReplies
                : ChannelPermission.SendMessages)) throw Error("Forbidden", "The bot cannot publish this result.");
        var moderation = await new EfAutoModAdmission(database, authorization, clock).CheckAsync(
            installation.BotProfileId,
            channel.Id, requestId, summary, hash, false, ct: ct);
        moderation.ThrowIfBlocked();
        var message = new Message(messageId, channel.Id, installation.BotProfileId, requestId, hash,
            channel.AdvanceMessageSequence(), summary, clock.GetUtcNow(), replyToMessageId,
            content.AttachmentIds?.Count > 0,
            useMarkdown: content.UseMarkdown);
        message.AttachBotContent(installation.Id, result.Id, result.ComponentRevision, result.MessageJson);
        if (Permissions(installation).Contains(BotPermissions.MessagesSend))
            message.SetMentions(await BotMentionResolver.ResolveAsync(database, authorization, channel.Id,
                message.Content, content.AllowedMentions, Permissions(installation).Contains(BotPermissions.MentionsSend), enabled: true, ct: ct));
        database.Messages.Add(message);
        await NewsChatEvents.AppendMessageCreatedAsync(database, message, channel.Type, message.CreatedAt, ct);
        await ValidateRichFilesAsync(installation, channel.Id, content, message.Id, ct, result.Id);
        await database.SaveChannelChangesAsync(ct);
        await AppendRichMessageEventAsync(channel, message, ChannelEventType.MessageCreated, ct);
    }

    private async Task<IReadOnlyList<BotResultAttachment>> ValidateRichFilesAsync(BotInstallation installation,
        Guid channelId, BotMessageContentDto content,
        Guid? messageId, CancellationToken ct, Guid? resultId = null, BotInteraction? privateInteraction = null)
    {
        var ids = (content.AttachmentIds ?? [])
            .Concat((content.Cards ?? []).SelectMany(c => new[] { c.ImageFileId, c.ThumbnailFileId }.OfType<Guid>()))
            .Distinct().ToArray();
        var privateAttachments = new List<BotResultAttachment>();
        switch (ids.Length)
        {
            case 0:
                return privateAttachments;
            case > AttachmentBudget.MaximumCount:
                throw Error("BotContentInvalid", "The total file attachment limit was exceeded.");
        }
        if (!Permissions(installation).Contains(BotPermissions.FilesWrite) &&
            !Permissions(installation).Contains(BotPermissions.FilesRead) &&
            !Permissions(installation).Contains("files.selected"))
            throw Error("BotPermissionNotGranted", "File publication requires approved file access.");
        var permissions = await authorization.GetEffectiveAsync(installation.BotProfileId, channelId, ct);
        if (messageId is not null && !permissions.Has(ChannelPermission.AttachFiles))
            throw Error("Forbidden", "The bot cannot attach files here.");
        var position = 0;
        var resolved = new HashSet<Guid>();
        var reader = new MessageAttachmentReader(database);
        foreach (var id in ids)
        {
            var upload = await database.FileUploads.AsNoTracking().SingleOrDefaultAsync(x =>
                (x.UploadId == id || x.FileId == id) && x.UserId == installation.BotProfileId &&
                x.ChannelId == channelId &&
                x.State == FileUploadState.Completed && x.FileId != null, ct);
            Guid fileId;
            string name;
            string type;
            if (upload is not null && Permissions(installation).Contains(BotPermissions.FilesWrite))
            {
                fileId = upload.FileId!.Value;
                name = upload.OriginalFileName;
                type = upload.ContentType;
            }
            else
            {
                var result = resultId is { } selectedResultId
                    ? _privateMessages.Find(selectedResultId, clock.GetUtcNow())?.Result ??
                      database.BotInteractionResults.Local.FirstOrDefault(x => x.Id == selectedResultId) ??
                      await database.BotInteractionResults.AsNoTracking()
                          .SingleOrDefaultAsync(x => x.Id == selectedResultId, ct)
                    : null;
                var now = clock.GetUtcNow();
                var selected = (result is not null || privateInteraction is not null) &&
                               Permissions(installation).Contains("files.selected")
                    ? await database.BotSelectedFileGrants.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.InstallationId == installation.Id &&
                        x.InteractionId ==
                        (privateInteraction != null ? privateInteraction.Id : result!.InteractionId) &&
                        x.UserId == (privateInteraction != null ? privateInteraction.UserId : result!.UserId) &&
                        x.ChannelId == channelId && x.AuthorizationGeneration == installation.AuthorizationGeneration &&
                        x.ExpiresAt > now &&
                        (x.UploadId == id || x.FileId == id), ct)
                    : null;
                if (selected is not null)
                {
                    if (messageId is not null && (!selected.AllowPublication ||
                                                  !Permissions(installation).Contains(BotPermissions.FilesWrite)))
                        throw Error("BotSelectedFilePublicationDenied",
                            "Publishing this selected private file requires explicit consent and file write access.");
                    var original = await database.FileUploads.AsNoTracking().SingleOrDefaultAsync(x =>
                                       x.UploadId == selected.UploadId && x.UserId == selected.UserId &&
                                       x.FileId == selected.FileId && x.State == FileUploadState.Completed, ct)
                                   ?? throw Error("FileSourceUnavailable", "The selected file is unavailable.");
                    fileId = selected.FileId;
                    name = original.OriginalFileName;
                    type = original.ContentType;
                }
                else
                {
                    var source = await (from attachment in database.MessageAttachments.AsNoTracking()
                                        join originalMessage in database.Messages.AsNoTracking() on attachment.MessageId equals
                                            originalMessage.Id
                                        where (attachment.AttachmentId == id || attachment.FileId == id) &&
                                              originalMessage.ChannelId == channelId && !originalMessage.IsDeleted
                                        select attachment).FirstOrDefaultAsync(ct);
                    if (source is null || !Permissions(installation).Contains(BotPermissions.FilesRead))
                        throw Error("FileSourceUnavailable",
                            "The selected file cannot be published by this installation.");
                    fileId = source.FileId;
                    name = source.DisplayName;
                    type = source.ContentType;
                }
            }

            if (!resolved.Add(fileId)) continue;
            var file = await reader.ReadReadyObjectAsync(fileId, "The file is unavailable.", ct);
            if (resultId is { } rid)
            {
                var attachment = new BotResultAttachment(rid, fileId, name, type, file.Size, position);
                if (messageId is null) privateAttachments.Add(attachment);
                else if (!database.BotResultAttachments.Local.Any(x => x.ResultId == rid && x.FileId == fileId))
                    database.BotResultAttachments.Add(attachment);
            }

            if (messageId is { } mid)
                database.MessageAttachments.Add(
                    new MessageAttachment(Guid.NewGuid(), mid, fileId, position, name, type));
            position++;
        }

        return privateAttachments;
    }

    private async Task AppendRichMessageEventAsync(Channel channel, Message message, ChannelEventType type,
        CancellationToken ct)
    {
        await ForumMessageAccess.ReadWriteAccessAsync(database, authorization, message.AuthorId,
            channel, ct, deleting: type == ChannelEventType.MessageDeleted);
        var now = clock.GetUtcNow();
        var effects = new SqliteMessageDeletionEffects(database);
        if (type == ChannelEventType.MessageDeleted)
            await effects.RemoveRelationsAsync(channel, message.Id, now, true, true, ct);
        var projected = await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, null, ct);
        await ForumMessageAccess.AppendActivityAsync(database, channel, projected,
            type == ChannelEventType.MessageCreated, now, ct);
        var payload = JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(projected));
        effects.AppendEvent(channel, message.Id, type, now, payload);
        if (type == ChannelEventType.MessageDeleted)
            await effects.RedactReceiptsAsync(message.Id, payload, ct);
    }
}
