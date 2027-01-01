namespace Rokat.Domain.Bots;

/// <summary>Owns a versioned interaction result with immutable visibility and independently invalidated controls.</summary>
public sealed class BotInteractionResult
{
    private BotInteractionResult()
    {
    }

    public BotInteractionResult(Guid id, Guid interactionId, Guid installationId, Guid channelId, Guid userId,
        bool isPublic, string messageJson, DateTimeOffset now, Guid? publicMessageId)
    {
        Id = id;
        InteractionId = interactionId;
        InstallationId = installationId;
        ChannelId = channelId;
        UserId = userId;
        IsPublic = isPublic;
        MessageJson = messageJson;
        CreatedAt = now;
        PublicMessageId = publicMessageId;
        OperationId = interactionId == Guid.Empty ? id : interactionId;
    }

    public Guid Id { get; private set; }
    public Guid InteractionId { get; private set; }
    public Guid InstallationId { get; private set; }
    public Guid ChannelId { get; private set; }
    public Guid UserId { get; private set; }
    public bool IsPublic { get; private set; }
    public string MessageJson { get; private set; } = "{}";
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid? PublicMessageId { get; private set; }
    public Guid OperationId { get; private set; }

    public void SetOperationContext(Guid operationId)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("An operation identity is required.");
        OperationId = operationId;
    }

    public long Version { get; private set; } = 1;
    public long ComponentRevision { get; private set; } = 1;
    public bool Deleted { get; private set; }

    public void Edit(long expectedVersion, string messageJson)
    {
        RequireVersion(expectedVersion);
        if (Deleted) throw new BotRuleException("BotResultDeleted", "The result was deleted.");
        MessageJson = messageJson;
        ComponentRevision++;
        Version++;
    }

    public void Delete(long expectedVersion)
    {
        RequireVersion(expectedVersion);
        if (Deleted) throw new BotRuleException("BotResultDeleted", "The result was deleted.");
        Deleted = true;
        ComponentRevision++;
        Version++;
    }

    public BotInteractionResult Snapshot()
    {
        return (BotInteractionResult)MemberwiseClone();
    }

    private void RequireVersion(long value)
    {
        if (Version != value) throw new BotRuleException("Conflict", "The result changed.");
    }
}
