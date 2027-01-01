namespace Rokat.Domain.Security;

/// <summary>Remembers a completed profile kick independently of administrative audit retention.</summary>
public sealed class ProfileKickReceipt
{
    private ProfileKickReceipt()
    {
    }

    public ProfileKickReceipt(Guid requestId, Guid actorId, Guid userId, DateTimeOffset createdAt)
    {
        RequestId = requestId;
        ActorId = actorId;
        UserId = userId;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public Guid RequestId { get; private set; }
    public Guid ActorId { get; private set; }
    public Guid UserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
