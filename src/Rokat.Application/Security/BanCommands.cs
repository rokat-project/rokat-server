namespace Rokat.Application.Security;

/// <summary>Evidence collected for one connection or authenticated request.</summary>
public sealed record BanRequestContext(
    Guid? UserId,
    string? IpAddress,
    HardwareFingerprint HardwareFingerprint,
    Guid? AuthSessionId = null,
    string? ClientVersion = null);

/// <summary>Safe result of evaluating active administrator bans.</summary>
public sealed record BanCheckResult(bool IsBanned, DateTimeOffset? ExpiresAt)
{
    public static BanCheckResult Allowed { get; } = new(false, null);
}

/// <summary>Describes a persisted ban for the server owner's administration view.</summary>
public sealed record BanSnapshot(
    Guid Id,
    Guid? UserId,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    string? IpAddress = null)
{
    public IReadOnlyList<BanDeviceSnapshot> Devices { get; init; } = [];
    public int IpAddressCount { get; init; }
    public string? DisplayName { get; init; }
    public string? Reason { get; init; }

    public bool IsActive(DateTimeOffset now)
    {
        return !RevokedAt.HasValue && (!ExpiresAt.HasValue || now.ToUniversalTime() < ExpiresAt.Value);
    }
}

public sealed record BanDeviceSnapshot(
    Guid Id,
    Guid? ProfileDeviceId,
    int Platform,
    IReadOnlyDictionary<string, string> DisplayComponents);

public sealed record ProfileDeviceSnapshot(
    Guid Id,
    int Platform,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    IReadOnlyDictionary<string, string> DisplayComponents,
    bool IsBlocked);

/// <summary>Records the client version and device associated with one observed profile session.</summary>
public sealed record SessionTechnicalInfoSnapshot(
    Guid SessionId,
    Guid? ProfileDeviceId,
    string? ClientVersion);

/// <summary>Reads the latest stored technical observations for a profile's authenticated sessions.</summary>
public interface ISessionTechnicalInfoReader
{
    Task<IReadOnlyList<SessionTechnicalInfoSnapshot>> ListSessionsAsync(Guid userId,
        CancellationToken cancellationToken = default);
}

/// <summary>Exposes the persistent device history to the server owner only.</summary>
public interface IProfileDeviceHistory
{
    Task<IReadOnlyList<ProfileDeviceSnapshot>> ListDevicesAsync(Guid userId,
        CancellationToken cancellationToken = default);
}

/// <summary>Creates an OR-combined ban through an administrator command.</summary>
public sealed record CreateBanCommand(
    Guid RequestId,
    Guid? UserId,
    string? IpAddress,
    HardwareFingerprint? HardwareFingerprint,
    DateTimeOffset? ExpiresAt,
    string? Reason,
    Guid? ActorId = null,
    bool IncludeAllDevices = false,
    Guid? DeviceId = null,
    Guid? ActorSessionId = null);

/// <summary>Revokes a previously-created ban idempotently.</summary>
public sealed record RevokeBanCommand(Guid RequestId, Guid BanId, Guid? ActorId = null, Guid? ActorSessionId = null);

/// <summary>Provides durable ban checks to admission and request middleware.</summary>
public interface IBanAdmission
{
    Task<BanCheckResult> CheckAsync(BanRequestContext context, DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>Persists the evidence attached to a newly-created auth session.</summary>
public interface ISessionFingerprintRecorder
{
    Task RecordAsync(Guid authSessionId, Guid userId, BanRequestContext context, DateTimeOffset capturedAt,
        CancellationToken cancellationToken = default);
}

/// <summary>Provides administrator ban commands and safe listing data.</summary>
public interface IBanManagement
{
    Task<IReadOnlyList<BanSnapshot>> ListAsync(CancellationToken cancellationToken = default);

    Task<BanSnapshot?> GetAsync(Guid banId, CancellationToken cancellationToken = default);

    Task<BanManagementResult> CreateAsync(CreateBanCommand command, DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeAsync(RevokeBanCommand command, DateTimeOffset now, CancellationToken cancellationToken = default);
}

/// <summary>Returns the created ban and sessions that must be revoked after commit.</summary>
public sealed record BanManagementResult(Guid BanId, IReadOnlyList<Guid> SessionIds,
    bool Replayed = false);
