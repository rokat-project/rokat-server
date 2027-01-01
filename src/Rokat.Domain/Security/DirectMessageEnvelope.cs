namespace Rokat.Domain.Security;

/// <summary>Describes the server-side outcome retained for a direct-message envelope.</summary>
public enum DirectMessageEnvelopeStatus
{
    Queued = 1,
    Delivered = 2,
    Expired = 3,
    Rejected = 4
}

/// <summary>Stores an opaque encrypted envelope and its delivery receipt for up to its original seven-day TTL.</summary>
public sealed class DirectMessageEnvelope
{
    private DirectMessageEnvelope()
    {
    }

    public DirectMessageEnvelope(Guid senderUserId, Guid recipientUserId, Guid senderInboxId,
        long senderGeneration, long recipientGeneration, Guid envelopeId, string sessionId, int messageType,
        string ciphertext, string payloadHash, string senderCurve25519IdentityKey, string senderEd25519IdentityKey,
        int payloadCharacters, long sequence, DateTimeOffset acceptedAt, DateTimeOffset expiresAt,
        Guid recipientInboxId, Guid conversationUserId, bool? notificationTarget = null)
    {
        if (senderUserId == Guid.Empty || recipientUserId == Guid.Empty || senderInboxId == Guid.Empty ||
            senderInboxId == recipientInboxId || recipientInboxId == Guid.Empty || conversationUserId == Guid.Empty ||
            conversationUserId == senderUserId || (recipientUserId != senderUserId && recipientUserId != conversationUserId) ||
            envelopeId == Guid.Empty || senderGeneration < 1 ||
            recipientGeneration < 1 || sequence < 1)
            throw new ArgumentException("Direct-message envelope identity is invalid.");
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ciphertext);
        SenderUserId = senderUserId;
        RecipientUserId = recipientUserId;
        SenderInboxId = senderInboxId;
        RecipientInboxId = recipientInboxId;
        ConversationUserId = conversationUserId;
        NotificationTarget = notificationTarget;
        SenderGeneration = senderGeneration;
        RecipientGeneration = recipientGeneration;
        EnvelopeId = envelopeId;
        SessionId = sessionId;
        MessageType = messageType;
        Ciphertext = ciphertext;
        PayloadHash = payloadHash;
        SenderCurve25519IdentityKey = senderCurve25519IdentityKey;
        SenderEd25519IdentityKey = senderEd25519IdentityKey;
        PayloadCharacters = payloadCharacters;
        Sequence = sequence;
        AcceptedAt = acceptedAt.ToUniversalTime();
        ExpiresAt = expiresAt.ToUniversalTime();
    }

    public Guid SenderUserId { get; private set; }
    public Guid RecipientUserId { get; private set; }
    public Guid SenderInboxId { get; private set; }
    public Guid RecipientInboxId { get; private set; }
    public Guid ConversationUserId { get; private set; }
    public bool? NotificationTarget { get; private set; }
    public long SenderGeneration { get; private set; }
    public long RecipientGeneration { get; private set; }
    public Guid EnvelopeId { get; private set; }
    public string SessionId { get; private set; } = string.Empty;
    public int MessageType { get; private set; }
    public string? Ciphertext { get; private set; }
    public string PayloadHash { get; private set; } = string.Empty;
    public string SenderCurve25519IdentityKey { get; private set; } = string.Empty;
    public string SenderEd25519IdentityKey { get; private set; } = string.Empty;
    public int PayloadCharacters { get; private set; }
    public long Sequence { get; private set; }
    public DateTimeOffset AcceptedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? DeliveredAt { get; private set; }
    public DateTimeOffset? RemovedAt { get; private set; }
    public DateTimeOffset? RejectedAt { get; private set; }

    /// <summary>Returns queued ciphertext, expires it, or returns its retained idempotent delivery receipt.</summary>
    public DirectMessageEnvelopeStatus Resolve(DateTimeOffset now) =>
        Resolve(ExpiresAt, DeliveredAt, RejectedAt, RemovedAt, now);

    /// <summary>Resolves a receipt without loading its ciphertext.</summary>
    public static DirectMessageEnvelopeStatus Resolve(DateTimeOffset expiresAt, DateTimeOffset? deliveredAt,
        DateTimeOffset? rejectedAt, DateTimeOffset? removedAt, DateTimeOffset now)
    {
        if (deliveredAt.HasValue) return DirectMessageEnvelopeStatus.Delivered;
        if (rejectedAt.HasValue) return DirectMessageEnvelopeStatus.Rejected;
        return removedAt.HasValue || expiresAt <= now ? DirectMessageEnvelopeStatus.Expired :
            DirectMessageEnvelopeStatus.Queued;
    }

    /// <summary>Erases ciphertext after durable recipient acknowledgement while retaining its receipt.</summary>
    public void Acknowledge(DateTimeOffset at)
    {
        ErasePayload();
        DeliveredAt ??= at.ToUniversalTime();
        RemovedAt ??= DeliveredAt;
    }

    /// <summary>Erases ciphertext and retains a generic rejection receipt after revocation or blocking.</summary>
    public void Reject(DateTimeOffset at)
    {
        if (ExpiresAt <= at)
        {
            Expire(at);
            return;
        }

        ErasePayload();
        RejectedAt ??= at.ToUniversalTime();
        RemovedAt ??= RejectedAt;
    }

    /// <summary>Marks an unacknowledged ciphertext expired and removes its delivery payload.</summary>
    public void Expire(DateTimeOffset at)
    {
        if (DeliveredAt.HasValue || RejectedAt.HasValue || ExpiresAt > at) return;
        ErasePayload();
        RemovedAt ??= at.ToUniversalTime();
    }

    private void ErasePayload()
    {
        if (Ciphertext is null) return;
        Ciphertext = null;
        NotificationTarget = null;
    }
}
