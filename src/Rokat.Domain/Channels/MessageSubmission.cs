using System.Collections.Immutable;
using Rokat.Domain.Files;

namespace Rokat.Domain.Channels;

/// <summary>Keeps one validated message payload unchanged between admission, hashing and persistence.</summary>
public sealed class MessageSubmission
{
    public MessageSubmission(string? content, IEnumerable<Guid>? attachmentIds, int? voiceDurationMilliseconds,
        Guid? replyToMessageId)
    {
        Content = content ?? string.Empty;
        AttachmentIds = attachmentIds?.ToImmutableArray() ?? [];
        VoiceDurationMilliseconds = voiceDurationMilliseconds;
        ReplyToMessageId = replyToMessageId;
        Message.ValidateSubmission(Content, AttachmentIds, VoiceDurationMilliseconds, ReplyToMessageId);
        try
        {
            AttachmentBudget.RequireCount(AttachmentIds.Count);
        }
        catch (FileRuleException exception)
        {
            throw new ChannelRuleException(ChannelRuleFailure.FileCountExceeded, exception.Message);
        }
    }

    public string Content { get; }
    public IReadOnlyList<Guid> AttachmentIds { get; }
    public int? VoiceDurationMilliseconds { get; }
    public Guid? ReplyToMessageId { get; }
}
