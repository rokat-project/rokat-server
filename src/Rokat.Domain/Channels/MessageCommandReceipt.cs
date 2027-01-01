namespace Rokat.Domain.Channels;

/// <summary>Stores an actor-scoped durable message mutation result for retries after a lost acknowledgement.</summary>
public sealed class MessageCommandReceipt
{
    private MessageCommandReceipt()
    {
    }

    public MessageCommandReceipt(Guid actorId, Guid requestId, string operation, Guid channelId, Guid messageId,
        string payloadHash, string resultPayload, DateTimeOffset createdAt)
    {
        if (actorId == Guid.Empty || requestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty)
            throw new ArgumentException("Command identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(resultPayload);
        ActorId = actorId;
        RequestId = requestId;
        Operation = operation;
        ChannelId = channelId;
        MessageId = messageId;
        PayloadHash = payloadHash;
        ResultPayload = resultPayload;
        CreatedAt = createdAt;
    }

    public Guid ActorId { get; private set; }
    public Guid RequestId { get; private set; }
    public string Operation { get; private set; } = string.Empty;
    public Guid ChannelId { get; private set; }
    public Guid MessageId { get; private set; }
    public string PayloadHash { get; private set; } = string.Empty;
    public string ResultPayload { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Replaces cached message content with its current tombstone after deletion or retention.</summary>
    public void RedactResult(string tombstonePayload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tombstonePayload);
        ResultPayload = tombstonePayload;
    }
}
