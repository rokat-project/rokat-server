namespace Rokat.Domain.Security;

/// <summary>Owns a shareable connection reference and its validity period without granting access rights.</summary>
public sealed class TrackedConnectionLink
{
    private TrackedConnectionLink()
    {
    }

    public TrackedConnectionLink(Guid id, string code, string name, DateTimeOffset createdAt, int? lifetimeHours)
    {
        if (id == Guid.Empty || code.Length != 32 || string.IsNullOrWhiteSpace(name) || name.Trim().Length > 80 ||
            lifetimeHours is <= 0 or > 87600)
            throw new ArgumentException("The connection link settings are invalid.");
        Id = id;
        Code = code;
        Name = name.Trim();
        CreatedAt = createdAt.ToUniversalTime();
        LifetimeHours = lifetimeHours;
        ExpiresAt = lifetimeHours is { } hours ? CreatedAt.AddHours(hours) : null;
    }

    public Guid Id { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public int? LifetimeHours { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public bool IsActive(DateTimeOffset now)
    {
        return RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
    }

    public void Revoke(DateTimeOffset now)
    {
        RevokedAt ??= now.ToUniversalTime();
    }
}

public sealed record ConnectionLinkUse(Guid LinkId, Guid UserId, DateTimeOffset ConnectedAt);
