namespace Rokat.Domain.Bots;

/// <summary>Stores only the digest of an independently operated bot's persistent machine credential.</summary>
public sealed class BotCredential
{
    private BotCredential()
    {
    }

    public BotCredential(Guid id, Guid installationId, string secretHash, DateTimeOffset now)
    {
        Id = id;
        InstallationId = installationId;
        SecretHash = secretHash;
        CreatedAt = now;
    }

    public Guid Id { get; private set; }
    public Guid InstallationId { get; private set; }
    public string SecretHash { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }

    public void Revoke(DateTimeOffset now)
    {
        RevokedAt ??= now;
    }
}

/// <summary>Holds short-lived opaque machine access independently of human profile sessions.</summary>
public sealed class BotSession
{
    private BotSession()
    {
    }

    public BotSession(Guid id, Guid installationId, string tokenHash, long generation, DateTimeOffset now,
        int apiVersion = 1)
    {
        if (apiVersion < 1)
            throw new BotRuleException("BotApiVersionUnsupported", "A supported bot API version is required.");
        Id = id;
        InstallationId = installationId;
        AccessTokenHash = tokenHash;
        AuthorizationGeneration = generation;
        ApiVersion = apiVersion;
        ExpiresAt = now.AddMinutes(15);
        LastActivityAt = now;
    }

    public Guid Id { get; private set; }
    public Guid InstallationId { get; private set; }
    public string AccessTokenHash { get; private set; } = "";
    public string? PreviousAccessTokenHash { get; private set; }
    public DateTimeOffset? PreviousAccessExpiresAt { get; private set; }
    public long AuthorizationGeneration { get; private set; }
    public int ApiVersion { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public DateTimeOffset LastActivityAt { get; private set; }
    public DateTimeOffset? ApplicationLeaseExpiresAt { get; private set; }

    public void Renew(string tokenHash, long generation, DateTimeOffset now)
    {
        PreviousAccessTokenHash = AccessTokenHash;
        PreviousAccessExpiresAt = now.AddSeconds(30);
        AccessTokenHash = tokenHash;
        AuthorizationGeneration = generation;
        ExpiresAt = now.AddMinutes(15);
        LastActivityAt = now;
        RevokedAt = null;
    }

    public void Revoke(DateTimeOffset now)
    {
        RevokedAt ??= now;
    }

}

/// <summary>Retains a secret-free result of one idempotent integration business command.</summary>
public sealed class BotCommandReceipt
{
    private BotCommandReceipt()
    {
    }

    public BotCommandReceipt(Guid actorId, Guid requestId, string operation, string payloadHash, string responseJson,
        DateTimeOffset now)
    {
        ActorId = actorId;
        RequestId = requestId;
        Operation = operation;
        PayloadHash = payloadHash;
        ResponseJson = responseJson;
        ExpiresAt = now.AddHours(24);
    }

    public Guid ActorId { get; private set; }
    public Guid RequestId { get; private set; }
    public string Operation { get; private set; } = "";
    public string PayloadHash { get; private set; } = "";
    public string ResponseJson { get; private set; } = "";
    public DateTimeOffset ExpiresAt { get; private set; }
}
