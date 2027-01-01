namespace Rokat.Domain.Security;

/// <summary>Represents an authenticated profile session with one fixed lifetime.</summary>
public sealed class AuthSession
{
    private AuthSession()
    {
    }

    private AuthSession(Guid id, Guid userId, long passwordVersion, string accessTokenSelector, string accessTokenHash,
        DateTimeOffset accessExpiresAt, Guid? deviceId)
    {
        if (id == Guid.Empty || userId == Guid.Empty)
            throw new ArgumentException("Session identities are required.");
        ArgumentOutOfRangeException.ThrowIfLessThan(passwordVersion, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessTokenSelector);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessTokenHash);
        Id = id;
        UserId = userId;
        PasswordVersion = passwordVersion;
        AccessTokenSelector = accessTokenSelector;
        AccessTokenHash = accessTokenHash;
        AccessExpiresAt = accessExpiresAt;
        DeviceId = deviceId;
    }

    /// <summary>Starts a single-credential session with one fixed expiry.</summary>
    public static AuthSession Start(Guid id, Guid userId, long passwordVersion, string accessTokenSelector,
        string accessTokenHash, DateTimeOffset expiresAt, Guid? deviceId = null)
    {
        return new AuthSession(id, userId, passwordVersion, accessTokenSelector, accessTokenHash, expiresAt, deviceId);
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public long PasswordVersion { get; private set; }
    public string AccessTokenSelector { get; private set; } = string.Empty;
    public string AccessTokenHash { get; private set; } = string.Empty;
    public DateTimeOffset AccessExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public Guid? DeviceId { get; private set; }

    public bool IsUsable(DateTimeOffset now)
    {
        return !RevokedAt.HasValue && now < AccessExpiresAt;
    }

    public void Revoke(DateTimeOffset at)
    {
        RevokedAt ??= at;
    }

    /// <summary>Advances the server password provenance for a preserved active session.</summary>
    public void UpdatePasswordVersion(long passwordVersion)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(passwordVersion, 1);
        PasswordVersion = passwordVersion;
    }
}
