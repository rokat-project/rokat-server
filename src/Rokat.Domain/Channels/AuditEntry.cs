namespace Rokat.Domain.Channels;

/// <summary>Records secret-free security changes attributed to the acting profile, including administrative actions.</summary>
public sealed class AuditEntry
{
    private AuditEntry()
    {
    }

    public AuditEntry(Guid id, Guid actorId, string action, Guid? targetId, DateTimeOffset createdAt,
        string? targetName = null, string? relatedName = null)
    {
        if (id == Guid.Empty || actorId == Guid.Empty) throw new ArgumentException("Audit identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        TargetName = targetName;
        RelatedName = relatedName;
        Id = id;
        ActorId = actorId;
        Action = action;
        TargetId = targetId;
        CreatedAt = createdAt.ToUniversalTime();
    }

    public string? TargetName { get; private set; }
    public string? RelatedName { get; private set; }
    public Guid Id { get; private set; }
    public Guid ActorId { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public Guid? TargetId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
