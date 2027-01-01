namespace Rokat.Domain.Security;

/// <summary>Stores an idempotent peer request result for a one-time or fallback prekey claim.</summary>
public sealed class DirectMessagePreKeyClaim
{
    private DirectMessagePreKeyClaim()
    {
    }

    public DirectMessagePreKeyClaim(Guid ownerUserId, Guid requesterUserId, Guid requestId, long generation,
        string keyId, string publicKey, string signature, string curve25519IdentityKey,
        string ed25519IdentityKey, bool isFallback, DateTimeOffset createdAt,
        Guid ownerInboxId, Guid requesterInboxId)
    {
        if (ownerUserId == Guid.Empty || requesterUserId == Guid.Empty || ownerInboxId == requesterInboxId ||
            ownerInboxId == Guid.Empty || requesterInboxId == Guid.Empty ||
            requestId == Guid.Empty || generation < 1)
            throw new ArgumentException("Prekey claim identity is invalid.");
        OwnerUserId = ownerUserId;
        OwnerInboxId = ownerInboxId;
        RequesterInboxId = requesterInboxId;
        RequesterUserId = requesterUserId;
        RequestId = requestId;
        Generation = generation;
        KeyId = DirectMessageKeyValidation.Required(keyId, 64);
        PublicKey = DirectMessageKeyValidation.Required(publicKey, 128);
        Signature = DirectMessageKeyValidation.Required(signature, 256);
        Curve25519IdentityKey = DirectMessageKeyValidation.Required(curve25519IdentityKey, 128);
        Ed25519IdentityKey = DirectMessageKeyValidation.Required(ed25519IdentityKey, 128);
        IsFallback = isFallback;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid OwnerUserId { get; private set; }
    public Guid OwnerInboxId { get; private set; }
    public Guid RequesterInboxId { get; private set; }
    public Guid RequesterUserId { get; private set; }
    public Guid RequestId { get; private set; }
    public long Generation { get; private set; }
    public string KeyId { get; private set; } = string.Empty;
    public string PublicKey { get; private set; } = string.Empty;
    public string Signature { get; private set; } = string.Empty;
    public string Curve25519IdentityKey { get; private set; } = string.Empty;
    public string Ed25519IdentityKey { get; private set; } = string.Empty;
    public bool IsFallback { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
