namespace Rokat.Domain.Security;

/// <summary>Owns one registered device's Olm identity and independent delivery sequence.</summary>
public sealed class DirectMessageInbox
{
    private DirectMessageInbox()
    {
    }

    public DirectMessageInbox(Guid userId, Guid inboxId, long generation, string curve25519IdentityKey,
        string ed25519IdentityKey, string fallbackKeyId, string fallbackPublicKey, string fallbackSignature,
        DateTimeOffset updatedAt, Guid deviceId, string profilePublicKey, string deviceSignature)
    {
        if (userId == Guid.Empty || inboxId == Guid.Empty || deviceId == Guid.Empty || generation < 1)
            throw new ArgumentException("Direct-message inbox identity is invalid.");
        UserId = userId;
        DeviceId = deviceId;
        ProfilePublicKey = DirectMessageKeyValidation.Required(profilePublicKey, 256);
        DeviceSignature = DirectMessageKeyValidation.Required(deviceSignature, 128);
        InboxId = inboxId;
        Generation = generation;
        Curve25519IdentityKey = DirectMessageKeyValidation.Required(curve25519IdentityKey, 128);
        Ed25519IdentityKey = DirectMessageKeyValidation.Required(ed25519IdentityKey, 128);
        FallbackKeyId = DirectMessageKeyValidation.Required(fallbackKeyId, 64);
        FallbackPublicKey = DirectMessageKeyValidation.Required(fallbackPublicKey, 128);
        FallbackSignature = DirectMessageKeyValidation.Required(fallbackSignature, 256);
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    public Guid UserId { get; private set; }
    public Guid DeviceId { get; private set; }
    public string ProfilePublicKey { get; private set; } = string.Empty;
    public string DeviceSignature { get; private set; } = string.Empty;
    public Guid InboxId { get; private set; }
    public long Generation { get; private set; }
    public string Curve25519IdentityKey { get; private set; } = string.Empty;
    public string Ed25519IdentityKey { get; private set; } = string.Empty;
    public string FallbackKeyId { get; private set; } = string.Empty;
    public string FallbackPublicKey { get; private set; } = string.Empty;
    public string FallbackSignature { get; private set; } = string.Empty;
    public long NextSequence { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Replaces published keys and optionally rotates the active inbox generation.</summary>
    public void Publish(Guid inboxId, string curve25519IdentityKey, string ed25519IdentityKey,
        string fallbackKeyId, string fallbackPublicKey, string fallbackSignature,
        bool activate, DateTimeOffset updatedAt, string deviceSignature)
    {
        if (inboxId == Guid.Empty) throw new ArgumentException("Inbox identity is required.", nameof(inboxId));
        if (activate)
        {
            DeviceSignature = DirectMessageKeyValidation.Required(deviceSignature, 128);
            Generation = checked(Generation + 1);
        }
        else
        {
            if (InboxId != inboxId)
                throw new InvalidOperationException("Only the active inbox may update its key bundle.");
            if (Curve25519IdentityKey != curve25519IdentityKey || Ed25519IdentityKey != ed25519IdentityKey)
                throw new InvalidOperationException("Identity keys may change only when an inbox generation activates.");
        }
        InboxId = inboxId;
        Curve25519IdentityKey = DirectMessageKeyValidation.Required(curve25519IdentityKey, 128);
        Ed25519IdentityKey = DirectMessageKeyValidation.Required(ed25519IdentityKey, 128);
        FallbackKeyId = DirectMessageKeyValidation.Required(fallbackKeyId, 64);
        FallbackPublicKey = DirectMessageKeyValidation.Required(fallbackPublicKey, 128);
        FallbackSignature = DirectMessageKeyValidation.Required(fallbackSignature, 256);
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    /// <summary>Allocates the next per-recipient ordering position for a queued envelope.</summary>
    public long AllocateSequence()
    {
        NextSequence = checked(NextSequence + 1);
        return NextSequence;
    }
}
