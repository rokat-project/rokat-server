using Rokat.Domain.Channels;

namespace Rokat.Domain.Files;

/// <summary>Validates immutable upload intent metadata and compares idempotent retries by content.</summary>
public sealed record FileUploadSpecification
{
    public FileUploadSpecification(FileUploadPurpose purpose, Guid? channelId, string fileName,
        string? contentType, long expectedLength)
    {
        if (!Enum.IsDefined(purpose)) throw new ArgumentOutOfRangeException(nameof(purpose));
        if (purpose is FileUploadPurpose.MessageAttachment or FileUploadPurpose.VoiceMessage &&
            (channelId is null || channelId == Guid.Empty))
            throw new ArgumentException("A message attachment upload requires a channel.", nameof(channelId));
        var normalizedName = FileDisplayName.Normalize(fileName);
        var normalizedType = string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType.Trim().ToLowerInvariant();
        if (normalizedType.Length > 255) throw new ArgumentOutOfRangeException(nameof(contentType));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedLength);
        if (purpose == FileUploadPurpose.VoiceMessage &&
            (expectedLength > 5 * 1024 * 1024 || normalizedType != "audio/ogg" ||
             !normalizedName.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)))
            throw new FileRuleException(FileRuleFailure.InvalidRequest, "Voice uploads require Ogg audio up to 5 MiB.");

        Purpose = purpose;
        ChannelId = channelId;
        FileName = normalizedName;
        ContentType = normalizedType;
        ExpectedLength = expectedLength;
    }

    public FileUploadPurpose Purpose { get; }
    public Guid? ChannelId { get; }
    public string FileName { get; }
    public string ContentType { get; }
    public long ExpectedLength { get; }

    /// <summary>Defines the permission mask for an upload purpose at both creation and later transport requests.</summary>
    public static ChannelPermission RequiredPermissionsFor(FileUploadPurpose purpose)
    {
        return purpose switch
        {
            FileUploadPurpose.Catalog => ChannelPermission.UseFileStorage,
            FileUploadPurpose.MessageAttachment => ChannelPermission.ViewChannel | ChannelPermission.SendMessages |
                                                   ChannelPermission.AttachFiles,
            FileUploadPurpose.VoiceMessage => ChannelPermission.ViewChannel | ChannelPermission.SendMessages |
                                              ChannelPermission.SendVoiceMessages,
            _ => throw new ArgumentOutOfRangeException(nameof(purpose))
        };
    }

    public static ChannelPermission RequiredPermissionsFor(FileUploadPurpose purpose, ChannelType type)
    {
        var permissions = RequiredPermissionsFor(purpose);
        return type switch
        {
            ChannelType.Forum => (permissions & ~ChannelPermission.SendMessages) |
                                 ChannelPermission.ReadForumHistory | ChannelPermission.CreateForumPosts,
            ChannelType.ForumPost => (permissions & ~ChannelPermission.SendMessages) |
                                     ChannelPermission.ReadForumHistory | ChannelPermission.SendForumReplies,
            _ => permissions
        };
    }

    public static void RequireChannel(FileUploadPurpose purpose, Channel channel)
    {
        if (channel.Type != ChannelType.Forum)
        {
            channel.RequireTextAvailable(true);
            return;
        }

        if (purpose != FileUploadPurpose.MessageAttachment)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest,
                "A forum accepts starter attachments only.");
        if (channel.IsArchived)
            throw new ChannelRuleException(ChannelRuleFailure.ArchivedChannel, "The forum is archived.");
    }
}
