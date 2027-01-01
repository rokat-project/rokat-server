namespace Rokat.Domain.Bots;

public enum BotInstallationIntentState
{
    PendingConsent,
    Connecting,
    Completed,
    Rejected,
    Cancelled,
    Expired,
    Failed
}

/// <summary>Owns an immutable manifest snapshot and the finite-lived consent-to-proof installation exchange.</summary>
public sealed class BotInstallationIntent
{
    private BotInstallationIntent()
    {
    }

    public BotInstallationIntent(Guid id, Guid requestId, string requestHash, Guid actorId,
        Guid administrationSessionId,
        Guid instanceId, string installationUrl, string applicationOrigin, string manifestJson, string manifestHash,
        DateTimeOffset now, string? observedIdentityKey = null)
    {
        Id = id;
        RequestId = requestId;
        RequestHash = requestHash;
        ActorId = actorId;
        AdministrationSessionId = administrationSessionId;
        InstanceId = instanceId;
        InstallationUrl = installationUrl;
        ApplicationOrigin = applicationOrigin;
        ObservedIdentityKey = observedIdentityKey;
        ManifestJson = manifestJson;
        ManifestHash = manifestHash;
        CreatedAt = now;
        ExpiresAt = now.AddMinutes(10);
        NextAttemptAt = now;
    }

    public Guid Id { get; private set; }
    public Guid RequestId { get; private set; }
    public string RequestHash { get; private set; } = "";
    public Guid ActorId { get; private set; }
    public Guid AdministrationSessionId { get; private set; }
    public Guid InstanceId { get; private set; }
    public string InstallationUrl { get; private set; } = "";
    public string ApplicationOrigin { get; private set; } = "";
    public string? ObservedIdentityKey { get; private set; }
    public string ManifestJson { get; private set; } = "";
    public string ManifestHash { get; private set; } = "";
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public BotInstallationIntentState State { get; private set; } = BotInstallationIntentState.PendingConsent;
    public long Version { get; private set; } = 1;
    public string PermissionsJson { get; private set; } = "[]";
    public string ChannelsJson { get; private set; } = "[]";
    public string ManageableRoleIdsJson { get; private set; } = "[]";
    public string? DisplayName { get; private set; }
    public string? CommandNamespace { get; private set; }
    public string? RemoteRequestId { get; private set; }
    public string? CodeChallenge { get; private set; }
    public Guid? InstallationId { get; private set; }
    public string? ExchangeProofHash { get; private set; }
    public DateTimeOffset? ReceiptExpiresAt { get; private set; }
    public string? ErrorCode { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>Checks the administrator's snapshot both before remote verification and at commit.</summary>
    public void RequireConsent(long expectedVersion, string manifestHash, DateTimeOffset now)
    {
        RequireLive(now);
        RequireVersion(expectedVersion);
        if (State != BotInstallationIntentState.PendingConsent || ManifestHash != manifestHash)
            throw new BotRuleException("Conflict", "The consent snapshot changed.");
    }

    public void Approve(long expectedVersion, string manifestHash, string permissionsJson, string channelsJson,
        long permissionCap, string displayName, string commandNamespace, DateTimeOffset now,
        string manageableRoleIdsJson = "[]")
    {
        RequireConsent(expectedVersion, manifestHash, now);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (displayName.Trim().Length > 128)
            throw new BotRuleException("InvalidRequest", "The display name is too long.");
        BotInstallationRules.RequireNamespace(commandNamespace);
        BotGrantPolicy.RequirePermissionCap(permissionCap);
        PermissionsJson = permissionsJson;
        ManageableRoleIdsJson = manageableRoleIdsJson;
        ChannelsJson = channelsJson;
        DisplayName = displayName.Trim();
        CommandNamespace = commandNamespace;
        State = BotInstallationIntentState.Connecting;
        Version++;
    }

    public void Cancel(long expectedVersion, DateTimeOffset now)
    {
        RequireVersion(expectedVersion);
        if (State is BotInstallationIntentState.Cancelled or BotInstallationIntentState.Rejected) return;
        RequireLive(now);
        if (State == BotInstallationIntentState.Completed)
            throw new BotRuleException("Conflict", "The installation is complete.");
        State = State == BotInstallationIntentState.PendingConsent
            ? BotInstallationIntentState.Rejected
            : BotInstallationIntentState.Cancelled;
        Version++;
    }

    public void BindChallenge(string remoteRequestId, string challenge, DateTimeOffset now)
    {
        RequireLive(now);
        if (State != BotInstallationIntentState.Connecting)
            throw new BotRuleException("Conflict", "The installation is not connecting.");
        if (CodeChallenge is not null && (CodeChallenge != challenge || RemoteRequestId != remoteRequestId))
            throw new BotRuleException("Conflict", "The external installation proof changed.");
        if (string.IsNullOrWhiteSpace(remoteRequestId) || string.IsNullOrEmpty(challenge) ||
            remoteRequestId.Length > 128 || challenge.Length != 43 ||
            challenge.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not '-' and not '_'))
            throw new BotRuleException("BotConfigurationInvalid", "The external proof is invalid.");
        RemoteRequestId = remoteRequestId;
        CodeChallenge = challenge;
        ErrorCode = null;
        Version++;
    }

    public void Complete(Guid installationId, string proofHash, DateTimeOffset now)
    {
        RequireLive(now);
        if (State != BotInstallationIntentState.Connecting || CodeChallenge is null)
            throw new BotRuleException("AuthorizationPending", "The installation proof is not ready.");
        InstallationId = installationId;
        ExchangeProofHash = proofHash;
        State = BotInstallationIntentState.Completed;
        ReceiptExpiresAt = now.AddHours(24);
        Version++;
    }

    public void Fail(string errorCode)
    {
        if (State != BotInstallationIntentState.Connecting) return;
        State = BotInstallationIntentState.Failed;
        ErrorCode = errorCode;
        Version++;
    }

    public void Retry(DateTimeOffset now)
    {
        RequireLive(now);
        Attempts++;
        ErrorCode = "BotServiceUnavailable";
        NextAttemptAt = now.AddSeconds(Math.Min(30, 1 << Math.Min(Attempts, 5)));
        Version++;
    }

    public void Expire(DateTimeOffset now)
    {
        if (now < ExpiresAt ||
            State is not (BotInstallationIntentState.PendingConsent or BotInstallationIntentState.Connecting)) return;
        State = BotInstallationIntentState.Expired;
        ErrorCode = "BotInstallationExpired";
        Version++;
    }

    private void RequireVersion(long expected)
    {
        if (Version != expected) throw new BotRuleException("Conflict", "The installation request changed.");
    }

    public void RequireLive(DateTimeOffset now)
    {
        if (now >= ExpiresAt) throw new BotRuleException("BotInstallationExpired", "The installation request expired.");
        if (State is BotInstallationIntentState.Cancelled or BotInstallationIntentState.Rejected
            or BotInstallationIntentState.Expired or BotInstallationIntentState.Failed)
            throw new BotRuleException("BotInstallationCancelled", "The installation request is closed.");
    }
}
