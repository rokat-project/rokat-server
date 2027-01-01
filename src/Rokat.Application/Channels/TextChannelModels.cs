using Rokat.Application.Security;
using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

/// <summary>Channel type exposed by the application layer without coupling it to wire contracts.</summary>
public enum TextChannelKind
{
    Text = 0,
    Voice = 1,
    Category = 2,
    Forum = 3,
    ForumPost = 4
}

/// <summary>Projects a channel's current access and whether it supports text subscriptions.</summary>
public sealed record TextChannelRecord(
    Guid Id,
    string Name,
    TextChannelKind Type,
    Guid? CategoryId,
    int Position,
    DateTimeOffset? ArchivedAt,
    long Version,
    long EventSequence,
    bool CanRead,
    bool CanSend,
    int? MaxParticipants = null,
    int MicrophoneBitrateKbps = 64,
    ChannelPermission Permissions = ChannelPermission.None,
    ChannelPermission CommonDeniedPermissions = ChannelPermission.None,
    bool IsAfk = false,
    bool IsTemporary = false,
    Guid? TemporaryOwnerId = null,
    bool IsAnnouncement = false,
    string? IconKey = null,
    ChannelPermission? EveryonePermissions = null)
{
    public IReadOnlyList<ChannelOverwriteRecord>? UpdatedOverwrites { get; init; }

    public bool SupportsSubscriptions =>
        Type is TextChannelKind.Text or TextChannelKind.Forum or TextChannelKind.ForumPost || IsTemporary;
}

public sealed record TextMessageRecord(
    Guid MessageId,
    Guid ChannelId,
    long Sequence,
    Guid AuthorId,
    string AuthorDisplayName,
    string? Content,
    string OriginalContentHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EditedAt,
    long Version,
    bool IsDeleted,
    Guid ClientMessageId,
    Guid? ReplyToMessageId = null,
    long AuthorAvatarVersion = 0,
    ReplyPreviewRecord? ReplyPreview = null,
    IReadOnlyList<ReactionSummaryRecord>? Reactions = null,
    IReadOnlyList<TextAttachmentRecord>? Attachments = null,
    Contracts.Channels.MessageKind Kind = Contracts.Channels.MessageKind.Text,
    PollDto? Poll = null,
    VoiceMessageDto? Voice = null,
    IReadOnlyList<Guid>? MentionedProfileIds = null,
    bool UseMarkdown = true,
    bool HasRemovedAttachments = false,
    Guid? AutoModEventId = null,
    bool IsBot = false,
    BotMessageContentDto? BotContent = null,
    Guid? BotInstallationId = null,
    Guid? BotSourceId = null,
    long? ComponentRevision = null,
    bool IsWebhook = false)
{
    /// <summary>Original direct profile ranges for this exact message version.</summary>
    public IReadOnlyList<MessageProfileMentionDto>? ProfileMentions { get; init; }
}

public sealed record LinkPreviewMessageRecord(long Version, bool IsDeleted, string? Content);

/// <summary>Application projection of one message attachment with no storage path or secret.</summary>
public sealed record TextAttachmentRecord(
    Guid AttachmentId,
    Guid FileId,
    string DisplayName,
    string ContentType,
    long Size,
    bool IsUnavailable = false,
    int? PreviewWidth = null,
    int? PreviewHeight = null,
    bool IsAnimated = false);

/// <summary>Recipient-visible source snapshot, versioned independently of the reply.</summary>
public sealed record ReplyPreviewRecord(
    Guid MessageId,
    Guid? AuthorId,
    string? AuthorDisplayName,
    long AuthorAvatarVersion,
    string? Content,
    bool IsDeleted,
    bool IsUnavailable,
    IReadOnlyList<TextAttachmentRecord>? Attachments = null,
    bool IsBot = false,
    bool IsWebhook = false,
    long SourceVersion = 0);

public sealed record ReactionSummaryRecord(string Emoji, int Count, bool IsMine);

public sealed record ReactionEventRecord(Guid MessageId, Guid UserId, string Emoji, int Count);

public sealed record TextHistoryPage(
    IReadOnlyList<TextMessageRecord> Messages,
    bool HasMore,
    long? NextBefore,
    long CurrentSequence = 0,
    long? NextAfter = null);

public sealed record TextBootstrapRecord(
    IReadOnlyList<TextChannelRecord> Channels,
    IReadOnlyDictionary<Guid, long> ScopeWatermarks,
    ChannelPermission ServerPermissions = ChannelPermission.None,
    Guid? StartTextChannelId = null,
    ChannelPermission? EveryoneServerPermissions = null);

public sealed record TextChannelEventRecord(
    Guid EventId,
    Guid ScopeId,
    long ScopeSequence,
    Rokat.Domain.Channels.ChannelEventType Type,
    TextMessageRecord? Message,
    TextChannelEventChannelRecord? Channel = null,
    long? PermissionRevision = null,
    ReactionEventRecord? Reaction = null,
    Guid? RelatedMessageId = null,
    Guid? ForumPostId = null,
    bool ForumPostDeleted = false)
{
    /// <summary>Current recipients of an edit delivered through the forum's activity stream.</summary>
    public ForumMessageMentionsRecord? ForumMessageMentions { get; init; }
}

/// <summary>Groups subscribers by mention status before sending a fixed-size update to each reader.</summary>
public sealed record ForumMessageMentionsRecord(
    long MessageSequence, long MessageVersion, IReadOnlySet<Guid> Recipients)
{
    public ForumMessageMentionsDto ForReader(Guid userId) =>
        new(MessageSequence, MessageVersion, Recipients.Contains(userId));
}

/// <summary>Stores channel metadata carried by a durable structural event.</summary>
public sealed record TextChannelEventChannelRecord(
    Guid Id,
    string Name,
    TextChannelKind Type,
    Guid? CategoryId,
    int Position,
    DateTimeOffset? ArchivedAt,
    long Version,
    int? MaxParticipants = null,
    int MicrophoneBitrateKbps = 64,
    bool IsAfk = false,
    bool IsTemporary = false,
    Guid? TemporaryOwnerId = null,
    bool IsAnnouncement = false,
    string? IconKey = null);

/// <summary>Serializes the non-message payload of a channel event.</summary>
public sealed record TextChannelEventPayload(
    TextChannelEventChannelRecord? Channel,
    long? PermissionRevision);

public sealed record TextEventReplayPage(
    IReadOnlyList<TextChannelEventRecord> Events,
    bool HasMore,
    long? NextAfter,
    long CurrentSequence);

public sealed record StoredMessageMutationResult(TextMessageRecord Message);

public sealed record StoredReactionMutationResult(
    Guid MessageId,
    IReadOnlyList<ReactionSummaryRecord> Reactions,
    bool Added,
    long ScopeSequence);

/// <summary>Persistence boundary for idempotent message reaction commands and their durable events.</summary>
public interface ITextReactionStore
{
    Task<StoredReactionMutationResult> AddAsync(SessionPrincipal actor, Guid requestId, Guid channelId, Guid messageId,
        string emoji, long? expectedMessageVersion, CancellationToken cancellationToken = default);

    Task<StoredReactionMutationResult> RemoveAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        string emoji, long? expectedMessageVersion, CancellationToken cancellationToken = default);
}

/// <summary>Persistence boundary for text channel reads and the atomic idempotent send operation.</summary>
public interface ITextChannelStore
{
    Task<IReadOnlyList<TextChannelRecord>> GetChannelsAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Reads requested channels and current access in one consistent snapshot, including forum topics.</summary>
    Task<IReadOnlyDictionary<Guid, TextChannelRecord>> GetChannelsAsync(Guid userId,
        IReadOnlyCollection<Guid> channelIds, CancellationToken cancellationToken = default);

    Task<TextBootstrapRecord> GetBootstrapAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<TextChannelRecord?> GetChannelAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<TextHistoryPage> GetHistoryAsync(Guid userId, Guid channelId, long? before, int limit,
        CancellationToken cancellationToken = default);

    Task<TextHistoryPage> GetNewerHistoryAsync(Guid userId, Guid channelId, long after, int limit,
        CancellationToken cancellationToken = default);

    Task<TextEventReplayPage> GetEventsAsync(Guid userId, Guid channelId, long after, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Stores a validated message and its ordered attachment links atomically.</summary>
    Task<StoredMessageMutationResult> SendMessageAsync(SessionPrincipal actor, Guid channelId, Guid clientMessageId,
        MessageSubmission submission, string originalContentHash, CancellationToken cancellationToken = default);

    Task<StoredMessageMutationResult> EditMessageAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        long expectedVersion,
        string content,
        IReadOnlyList<Guid>? removedAttachmentIds = null, CancellationToken cancellationToken = default);

    Task<StoredMessageMutationResult> DeleteMessageAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        long expectedVersion,
        bool moderator, CancellationToken cancellationToken = default);
}
