namespace Rokat.Domain.Media;

/// <summary>Protects a room moderation request identity against reuse with different effects by the same actor.</summary>
public sealed class MediaCommandReceipt
{
    private MediaCommandReceipt()
    {
    }

    public MediaCommandReceipt(Guid actorId, Guid requestId, Guid channelId, string payloadHash,
        DateTimeOffset createdAt,
        Guid? restrictionId = null)
    {
        if (actorId == Guid.Empty || requestId == Guid.Empty || channelId == Guid.Empty)
            throw new ArgumentException("Actor, request and channel identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadHash);
        if (payloadHash.Length != 64)
            throw new ArgumentException("A canonical command hash is required.", nameof(payloadHash));
        ActorId = actorId;
        RequestId = requestId;
        ChannelId = channelId;
        PayloadHash = payloadHash;
        CreatedAt = createdAt.ToUniversalTime();
        RestrictionId = restrictionId;
    }

    public Guid ActorId { get; private set; }
    public Guid RequestId { get; private set; }
    public Guid ChannelId { get; private set; }
    public Guid? RestrictionId { get; private set; }
    public string PayloadHash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }

    public bool Matches(string payloadHash)
    {
        return string.Equals(PayloadHash, payloadHash, StringComparison.Ordinal);
    }
}
