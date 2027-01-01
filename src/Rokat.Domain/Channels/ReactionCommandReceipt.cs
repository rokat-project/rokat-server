namespace Rokat.Domain.Channels;

/// <summary>Stores an actor-scoped reaction command result for safe retries after lost acknowledgements.</summary>
public sealed class ReactionCommandReceipt
{
    private ReactionCommandReceipt()
    {
    }

    public ReactionCommandReceipt(Guid actorId, Guid requestId, string operation, Guid channelId, Guid messageId,
        string emoji, string payloadHash, string resultPayload, DateTimeOffset createdAt)
    {
        if (actorId == Guid.Empty || requestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty)
            throw new ArgumentException("Command identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(emoji);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(resultPayload);
        ActorId = actorId;
        RequestId = requestId;
        Operation = operation;
        ChannelId = channelId;
        MessageId = messageId;
        Emoji = emoji;
        PayloadHash = payloadHash;
        ResultPayload = resultPayload;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid ActorId { get; private set; }
    public Guid RequestId { get; private set; }
    public string Operation { get; private set; } = string.Empty;
    public Guid ChannelId { get; private set; }
    public Guid MessageId { get; private set; }
    public string Emoji { get; private set; } = string.Empty;
    public string PayloadHash { get; private set; } = string.Empty;
    public string ResultPayload { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
}
