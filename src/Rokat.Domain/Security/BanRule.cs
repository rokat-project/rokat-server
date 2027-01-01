namespace Rokat.Domain.Security;

/// <summary>Represents an administrator ban and its server-side lifetime.</summary>
public sealed class BanRule
{
    private BanRule()
    {
    }

    public BanRule(Guid id, DateTimeOffset createdAt, DateTimeOffset? expiresAt, string? reason)
    {
        if (id == Guid.Empty) throw new ArgumentException("Ban identity is required.", nameof(id));
        // The accepted deadline and every subsequent receipt response use the same UTC millisecond precision.
        var expiry = expiresAt is { } instant
            ? (DateTimeOffset?)DateTimeOffset.FromUnixTimeMilliseconds(instant.ToUnixTimeMilliseconds())
            : null;
        if (expiry.HasValue && expiry.Value <= createdAt)
            throw new ArgumentException("Ban expiry must be later than creation time.", nameof(expiresAt));
        if (reason is { Length: > 512 }) throw new ArgumentOutOfRangeException(nameof(reason));

        Id = id;
        CreatedAt = createdAt.ToUniversalTime();
        ExpiresAt = expiry;
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        Version = 1;
    }

    public Guid Id { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? Reason { get; private set; }
    public long Version { get; private set; }

    /// <summary>Revokes this rule without restoring sessions that were already disconnected.</summary>
    public void Revoke(DateTimeOffset at)
    {
        if (RevokedAt.HasValue) return;

        var nextVersion = checked(Version + 1);
        RevokedAt = at.ToUniversalTime();
        Version = nextVersion;
    }
}
