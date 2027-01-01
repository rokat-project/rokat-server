namespace Rokat.Domain.Security;

/// <summary>Stores a profile's one-way block rule for another profile.</summary>
public sealed class DirectMessageBlock
{
    private DirectMessageBlock()
    {
    }

    public DirectMessageBlock(Guid ownerUserId, Guid blockedUserId, DateTimeOffset createdAt)
    {
        if (ownerUserId == Guid.Empty || blockedUserId == Guid.Empty || ownerUserId == blockedUserId)
            throw new ArgumentException("Block identities are invalid.");
        OwnerUserId = ownerUserId;
        BlockedUserId = blockedUserId;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid OwnerUserId { get; private set; }
    public Guid BlockedUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
