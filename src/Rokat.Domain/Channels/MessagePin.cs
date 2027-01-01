namespace Rokat.Domain.Channels;

/// <summary>Records an identified message pin with its author and UTC creation instant.</summary>
public sealed class MessagePin
{
    private MessagePin()
    {
    }

    public MessagePin(Guid channelId, Guid messageId, Guid pinnedByUserId, DateTimeOffset pinnedAt)
    {
        if (channelId == Guid.Empty || messageId == Guid.Empty || pinnedByUserId == Guid.Empty)
            throw new ArgumentException("Channel, message and pin author identities are required.");
        ChannelId = channelId;
        MessageId = messageId;
        PinnedByUserId = pinnedByUserId;
        PinnedAt = pinnedAt.ToUniversalTime();
    }

    public Guid ChannelId { get; private set; }
    public Guid MessageId { get; private set; }
    public Guid PinnedByUserId { get; private set; }
    public DateTimeOffset PinnedAt { get; private set; }
}
