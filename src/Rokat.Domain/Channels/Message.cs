using System.Text.Json;

namespace Rokat.Domain.Channels;

/// <summary>Stores one immutable-client-key message in a channel history.</summary>
public sealed class Message
{
    public const int MaximumContentLength = 4000;
    public const int MaximumVoiceDurationMilliseconds = 180000;

    private Message()
    {
    }

    public Message(
        Guid id,
        Guid channelId,
        Guid authorId,
        Guid clientMessageId,
        string originalContentHash,
        long sequence,
        string? content,
        DateTimeOffset createdAt,
        Guid? replyToMessageId = null,
        bool hasAttachments = false,
        MessageKind kind = MessageKind.Text,
        int? voiceDurationMilliseconds = null,
        bool useMarkdown = true)
    {
        if (id == Guid.Empty || channelId == Guid.Empty || authorId == Guid.Empty || clientMessageId == Guid.Empty)
            throw new ArgumentException("Message identities are required.");

        ArgumentException.ThrowIfNullOrWhiteSpace(originalContentHash);
        if (originalContentHash.Length > 128) throw new ArgumentOutOfRangeException(nameof(originalContentHash));
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        content ??= string.Empty;
        ValidateContent(content, hasAttachments, kind, voiceDurationMilliseconds);
        if (replyToMessageId == id)
            throw new ArgumentException("A message cannot reply to itself.", nameof(replyToMessageId));

        Id = id;
        ChannelId = channelId;
        AuthorId = authorId;
        ClientMessageId = clientMessageId;
        OriginalContentHash = originalContentHash;
        Sequence = sequence;
        Content = content;
        CreatedAt = createdAt.ToUniversalTime();
        ReplyToMessageId = replyToMessageId;
        Kind = kind;
        VoiceDurationMilliseconds = voiceDurationMilliseconds;
        UseMarkdown = kind == MessageKind.Text && useMarkdown;
    }

    public Guid Id { get; private set; }
    public string? BotContentJson { get; private set; }
    public Guid? BotInstallationId { get; private set; }
    public Guid? BotSourceId { get; private set; }
    public long? ComponentRevision { get; private set; }

    public void AttachBotContent(Guid installationId, Guid sourceId, long componentRevision, string json)
    {
        if (IsDeleted || installationId == Guid.Empty || sourceId == Guid.Empty || componentRevision < 1)
            throw new ArgumentException("A current bot source is required.");
        if (BotInstallationId.HasValue && BotInstallationId != installationId)
            throw new InvalidOperationException("Bot authorship cannot change.");
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        BotInstallationId = installationId;
        BotSourceId = sourceId;
        ComponentRevision = componentRevision;
        BotContentJson = json;
    }

    public void AttachWebhookContent(string json)
    {
        if (IsDeleted || BotInstallationId.HasValue)
            throw new InvalidOperationException("The message cannot accept webhook content.");
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        BotContentJson = json;
    }

    public Guid ChannelId { get; private set; }
    public Guid AuthorId { get; private set; }
    public Guid ClientMessageId { get; private set; }
    public Guid? ReplyToMessageId { get; private set; }
    public string OriginalContentHash { get; private set; } = string.Empty;
    public long Sequence { get; private set; }
    public string Content { get; private set; } = string.Empty;
    public bool UseMarkdown { get; private set; } = true;
    public long Version { get; private set; } = 1;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? EditedAt { get; private set; }
    public bool IsDeleted { get; private set; }
    public bool HasRemovedAttachments { get; private set; }
    public MessageKind Kind { get; private set; }
    public Guid? AutoModEventId { get; private set; }

    public void AttachAutoModEvent(Guid id)
    {
        if (Kind != MessageKind.AutoModAlert || id == Guid.Empty)
            throw new ArgumentException("Only server-generated alerts can reference moderation events.");
        AutoModEventId = id;
    }

    public int? VoiceDurationMilliseconds { get; private set; }
    public string MentionedProfileIdsJson { get; private set; } = "[]";
    public string ProfileMentionsJson { get; private set; } = "[]";

    /// <summary>Validates the whole publish command before transport, decoding or sequence allocation.</summary>
    public static void ValidateSubmission(string? content, IReadOnlyList<Guid> attachmentIds,
        int? voiceDurationMilliseconds, Guid? replyToMessageId)
    {
        if (attachmentIds.Any(x => x == Guid.Empty) || attachmentIds.Distinct().Count() != attachmentIds.Count)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "The attachment list contains a duplicate or invalid source.");
        if (replyToMessageId == Guid.Empty)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The reply target is invalid.");
        if (voiceDurationMilliseconds.HasValue && attachmentIds.Count != 1)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "A voice message requires one recording of at most three minutes and no caption.");
        ValidateContent(content ?? string.Empty, attachmentIds.Count > 0,
            voiceDurationMilliseconds.HasValue ? MessageKind.Voice : MessageKind.Text, voiceDurationMilliseconds);
    }

    private static void ValidateContent(string content, bool hasAttachments, MessageKind kind,
        int? voiceDurationMilliseconds)
    {
        if (!Enum.IsDefined(kind))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The message kind is invalid.");
        if (content.Length > MaximumContentLength ||
            (string.IsNullOrWhiteSpace(content) && !hasAttachments && kind != MessageKind.Poll))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "The message content is invalid.");
        if ((kind == MessageKind.Voice && (!hasAttachments || !string.IsNullOrWhiteSpace(content) ||
                                           voiceDurationMilliseconds is null or <= 0
                                               or > MaximumVoiceDurationMilliseconds)) ||
            (kind != MessageKind.Voice && voiceDurationMilliseconds.HasValue))
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "A voice message requires one recording of at most three minutes and no caption.");
    }

    public void RequireCanPin(bool pinExists, int pinnedMessageCount)
    {
        if (IsDeleted)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage, "A deleted message cannot be pinned.");
        if (!pinExists && pinnedMessageCount >= 10)
            throw new ChannelRuleException(ChannelRuleFailure.PinLimitReached,
                "A channel can have at most ten pinned messages.");
    }

    public void RequireCanReact(long? expectedVersion)
    {
        if (IsDeleted)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "A deleted message cannot have reactions.");
        if (expectedVersion is { } version) RequireVersion(version);
    }

    public void RequireMutation(Guid actorId, long expectedVersion, bool editing, bool moderator)
    {
        var allowed = (!editing && moderator) || AuthorId == actorId;
        if (!allowed)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "Only the author can change this message.");
        RequireVersion(expectedVersion);
        if (!editing) return;
        if (IsDeleted)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "A deleted message cannot be edited.");
        if (Kind != MessageKind.Text)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "Polls and voice messages cannot be edited.");
    }

    private void RequireVersion(long expectedVersion)
    {
        if (Version != expectedVersion)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "The message changed since it was loaded.");
    }

    private void RequireRemovableAttachment()
    {
        if (Kind == MessageKind.Voice)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest,
                "Delete the voice message instead of its recording attachment.");
    }

    /// <summary>Protects author and moderator attachment removal using current channel and storage permission facts.</summary>
    public void RequireAttachmentRemoval(Guid actorId, ChannelPermission channelPermissions,
        ChannelPermission serverPermissions, bool channelArchived)
    {
        RequireRemovableAttachment();
        const ChannelPermission channelModeration = ChannelPermission.ViewChannel | ChannelPermission.ManageMessages;
        var moderator = (channelPermissions & channelModeration) == channelModeration ||
                        serverPermissions.HasFlag(ChannelPermissionRequirements.FileStorageManagement);
        if (!(AuthorId == actorId && channelPermissions.HasFlag(ChannelPermission.ViewChannel)) && !moderator)
            throw new ChannelRuleException(ChannelRuleFailure.Forbidden, "The attachment cannot be removed.");
        if (channelArchived && !moderator)
            throw new ChannelRuleException(ChannelRuleFailure.ArchivedChannel, "The channel is archived.");
    }

    /// <summary>Revises or deletes the message after its attachment is removed, preserving rendering permissions.</summary>
    public void AttachmentRemoved(bool hasRemainingAttachments, DateTimeOffset at)
    {
        RequireRemovableAttachment();
        if (string.IsNullOrWhiteSpace(Content) && !hasRemainingAttachments) Delete(at);
        else if (!IsDeleted) Edit(Content, at, hasRemainingAttachments, UseMarkdown, true);
    }

    /// <summary>Revises text or deletes a voice recording when storage maintenance removes its attachments.</summary>
    public void ClearStoredAttachments(bool hasRemainingAttachments, DateTimeOffset at)
    {
        if (IsDeleted) return;
        if (Kind == MessageKind.Voice)
        {
            if (hasRemainingAttachments)
                throw new ChannelRuleException(ChannelRuleFailure.InvalidRequest,
                    "A voice message cannot retain a partial recording.");
            Delete(at);
        }
        else
        {
            AttachmentRemoved(hasRemainingAttachments, at);
        }
    }

    /// <summary>Stores authorized profile links for this version, excluding self only from notification targets.</summary>
    public void SetMentions(MessageMentions mentions)
    {
        ArgumentNullException.ThrowIfNull(mentions);
        if (IsDeleted) throw new InvalidOperationException("A deleted message cannot mention profiles.");
        var end = 0;
        foreach (var reference in mentions.Profiles)
        {
            if (reference.ProfileId == Guid.Empty || reference.Offset < end || reference.Length < 2 ||
                reference.Offset > Content.Length - reference.Length || Content[reference.Offset] != '@')
                throw new ArgumentException("Invalid direct mention range.", nameof(mentions));
            end = reference.Offset + reference.Length;
        }

        MentionedProfileIdsJson = JsonSerializer.Serialize(mentions.Recipients
            .Where(id => id != Guid.Empty && id != AuthorId).Distinct().Order().ToArray());
        ProfileMentionsJson = JsonSerializer.Serialize(mentions.Profiles);
    }

    /// <summary>Updates the text while preserving the original idempotency hash.</summary>
    public void Edit(string? content, DateTimeOffset at, bool hasAttachments = false, bool useMarkdown = true,
        bool attachmentsRemoved = false)
    {
        if (Kind != MessageKind.Text)
            throw new ChannelRuleException(ChannelRuleFailure.InvalidMessage,
                "Polls and voice messages cannot be edited.");
        content ??= string.Empty;
        if (IsDeleted)
            throw new ChannelRuleException(ChannelRuleFailure.Conflict, "A deleted message cannot be edited.");
        ValidateContent(content, hasAttachments || attachmentsRemoved, Kind, null);
        if (attachmentsRemoved && string.IsNullOrWhiteSpace(content) && !hasAttachments)
        {
            Delete(at);
            return;
        }

        var nextVersion = checked(Version + 1);
        if (Content != content)
        {
            MentionedProfileIdsJson = "[]";
            ProfileMentionsJson = "[]";
        }
        Content = content;
        HasRemovedAttachments |= attachmentsRemoved;
        EditedAt = at.ToUniversalTime();
        UseMarkdown = useMarkdown;
        Version = nextVersion;
    }

    /// <summary>Removes message content while retaining the idempotency record.</summary>
    public void Delete(DateTimeOffset at)
    {
        if (IsDeleted) return;
        var nextVersion = checked(Version + 1);
        var nextComponentRevision = ComponentRevision.HasValue ? checked(ComponentRevision + 1) : null;
        Content = string.Empty;
        BotContentJson = null;
        ComponentRevision = nextComponentRevision;
        MentionedProfileIdsJson = "[]";
        ProfileMentionsJson = "[]";
        IsDeleted = true;
        EditedAt = at.ToUniversalTime();
        Version = nextVersion;
    }
}
