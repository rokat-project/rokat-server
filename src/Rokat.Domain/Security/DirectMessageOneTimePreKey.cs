namespace Rokat.Domain.Security;

/// <summary>Stores a public one-time Olm prekey until a single peer claims it.</summary>
public sealed class DirectMessageOneTimePreKey
{
    private DirectMessageOneTimePreKey()
    {
    }

    public DirectMessageOneTimePreKey(Guid userId, string keyId, string publicKey, string signature,
        DateTimeOffset publishedAt, Guid inboxId)
    {
        if (userId == Guid.Empty) throw new ArgumentException("Profile identity is required.", nameof(userId));
        UserId = userId;
        if (inboxId == Guid.Empty) throw new ArgumentException("Inbox identity is required.", nameof(inboxId));
        InboxId = inboxId;
        KeyId = DirectMessageKeyValidation.Required(keyId, 64);
        PublicKey = DirectMessageKeyValidation.Required(publicKey, 128);
        Signature = DirectMessageKeyValidation.Required(signature, 256);
        PublishedAt = publishedAt.ToUniversalTime();
    }

    public Guid UserId { get; private set; }
    public Guid InboxId { get; private set; }
    public string KeyId { get; private set; } = string.Empty;
    public string PublicKey { get; private set; } = string.Empty;
    public string Signature { get; private set; } = string.Empty;
    public DateTimeOffset PublishedAt { get; private set; }
    public Guid? ClaimedByUserId { get; private set; }
    public Guid? ClaimRequestId { get; private set; }

    /// <summary>Marks this prekey claimed once while preserving it for idempotent retries by the same requester.</summary>
    public void Claim(Guid requesterUserId, Guid requestId)
    {
        if (requesterUserId == Guid.Empty || requestId == Guid.Empty)
            throw new ArgumentException("Prekey claim identity is invalid.");
        if (ClaimedByUserId.HasValue)
        {
            if (ClaimedByUserId == requesterUserId && ClaimRequestId == requestId) return;
            throw new InvalidOperationException("The one-time prekey has already been claimed.");
        }

        ClaimedByUserId = requesterUserId;
        ClaimRequestId = requestId;
    }
}
