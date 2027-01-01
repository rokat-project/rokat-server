namespace Rokat.Domain.Files;

/// <summary>Links one ready file object to a message while preserving display metadata and ordering.</summary>
public sealed class MessageAttachment
{
    private MessageAttachment()
    {
    }

    public MessageAttachment(Guid attachmentId, Guid messageId, Guid fileId, int position, string displayName,
        string contentType)
    {
        if (attachmentId == Guid.Empty || messageId == Guid.Empty || fileId == Guid.Empty)
            throw new ArgumentException("Attachment identities are required.");
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (displayName.Trim().Length > 255) throw new ArgumentOutOfRangeException(nameof(displayName));
        if (contentType.Trim().Length > 255) throw new ArgumentOutOfRangeException(nameof(contentType));
        AttachmentId = attachmentId;
        MessageId = messageId;
        FileId = fileId;
        Position = position;
        DisplayName = displayName.Trim();
        ContentType = contentType.Trim();
    }

    public Guid AttachmentId { get; private set; }
    public Guid MessageId { get; private set; }
    public Guid FileId { get; private set; }
    public int Position { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public string ContentType { get; private set; } = string.Empty;
}
