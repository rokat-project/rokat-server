namespace Rokat.Domain.Channels;

/// <summary>Stores one user-owned Unicode reaction on a message.</summary>
public sealed class MessageReaction
{
    private MessageReaction()
    {
    }

    public MessageReaction(Guid messageId, Guid userId, string emoji, DateTimeOffset createdAt)
    {
        if (messageId == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Reaction identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(emoji);
        if (emoji.Length > 128 || emoji.Any(char.IsControl) || emoji.Any(char.IsWhiteSpace))
            throw new ArgumentOutOfRangeException(nameof(emoji));
        MessageId = messageId;
        UserId = userId;
        Emoji = emoji;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid MessageId { get; private set; }
    public Guid UserId { get; private set; }
    public string Emoji { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
}
