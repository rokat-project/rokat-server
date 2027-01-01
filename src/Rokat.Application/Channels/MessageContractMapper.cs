namespace Rokat.Application.Channels;

/// <summary>Maps recipient-specific message projections to the shared chat and forum response.</summary>
public static class MessageContractMapper
{
    public static MessageDto ToContract(TextMessageRecord message)
    {
        return new MessageDto(
            message.MessageId, message.ChannelId, message.Sequence, message.AuthorId, message.AuthorDisplayName,
            message.Content, message.CreatedAt, message.EditedAt, message.Version, message.IsDeleted,
            message.ClientMessageId,
            message.AuthorAvatarVersion,
            message.ReplyPreview is { } reply
                ? new ReplyPreviewDto(reply.MessageId, reply.AuthorId, reply.AuthorDisplayName,
                    reply.AuthorAvatarVersion, reply.Content, reply.IsDeleted, reply.IsUnavailable,
                    reply.Attachments?.Select(ToContract).ToArray(), reply.IsBot, reply.IsWebhook)
                {
                    SourceVersion = reply.SourceVersion
                }
                : null,
            message.Reactions?.Select(x => new ReactionSummaryDto(x.Emoji, x.Count, x.IsMine)).ToArray(),
            message.Attachments?.Select(ToContract).ToArray(),
            message.Kind, message.Poll, message.Voice, message.MentionedProfileIds, message.UseMarkdown,
            message.HasRemovedAttachments, message.AutoModEventId, message.IsBot, message.BotContent,
            message.BotInstallationId, message.BotSourceId, message.IsWebhook, message.ComponentRevision)
        {
            ProfileMentions = message.ProfileMentions
        };
    }

    private static FileAttachmentDto ToContract(TextAttachmentRecord attachment)
    {
        return new FileAttachmentDto(
            attachment.FileId, attachment.DisplayName, attachment.Size, attachment.ContentType, attachment.AttachmentId,
            attachment.IsUnavailable, attachment.PreviewWidth, attachment.PreviewHeight, attachment.IsAnimated);
    }
}
