namespace Rokat.Domain.Channels;

/// <summary>Retains command identity and canonical payload hashes without serializing private poll results.</summary>
public sealed class ChatFeatureReceipt
{
    private ChatFeatureReceipt()
    {
    }

    public ChatFeatureReceipt(Guid actorId, Guid requestId, Guid messageId, string operation, string payloadHash,
        DateTimeOffset createdAt)
    {
        ActorId = actorId;
        RequestId = requestId;
        MessageId = messageId;
        Operation = operation;
        PayloadHash = payloadHash;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid ActorId { get; private set; }
    public Guid RequestId { get; private set; }
    public Guid MessageId { get; private set; }
    public string Operation { get; private set; } = string.Empty;
    public string PayloadHash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
}
