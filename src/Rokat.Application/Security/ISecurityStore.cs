using Rokat.Domain.Operations;
using Rokat.Domain.Security;

namespace Rokat.Application.Security;

/// <summary>Persists profiles, credentials and sessions within atomic security operations.</summary>
public interface ISecurityStore
{
    Task<User?> FindUserAsync(Guid userId, CancellationToken cancellationToken = default);
    Task AddUserAsync(User user, CancellationToken cancellationToken = default);

    /// <summary>Expires old Network data before recording confirmed activity in the current mutation.</summary>
    Task RecordProfileActivityAsync(User user, DateTimeOffset observedAt, CancellationToken cancellationToken);

    /// <summary>Persists heartbeat activity on a bounded cadence using the row last read by the request.</summary>
    Task RecordUserActivityHeartbeatAsync(Guid userId, DateTimeOffset observedAt, DateTimeOffset? knownLastSeenAt,
        CancellationToken cancellationToken = default);

    /// <summary>Locks the credential's profile and rechecks admission against concurrent profile retirement.</summary>
    Task<ProfileCredential?> LockProfileCredentialAsync(string selector, CancellationToken cancellationToken = default);

    Task AddProfileCredentialAsync(ProfileCredential credential, CancellationToken cancellationToken = default);

    /// <summary>Locks the profile before its current session and reloads mutable session facts inside a transaction.</summary>
    Task<AuthSession?> LockAuthSessionAsync(Guid userId, Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<AuthSession?> FindAuthSessionByAccessSelectorAsync(string selector,
        CancellationToken cancellationToken = default);

    Task AddAuthSessionAsync(AuthSession session, CancellationToken cancellationToken = default);
    Task<UserDevice?> FindUserDeviceAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken = default);
    Task AddUserDeviceAsync(UserDevice device, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UserDevice>> FindUserDevicesAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Identifies the permanent creator profile independently of temporary administrator sessions.</summary>
    Task<bool> IsCreatorAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Atomically claims an unowned server and assigns its protected creator role.</summary>
    Task ClaimCreatorAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuthSession>> FindActiveAuthSessionsAsync(DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<ServerSettings?> GetServerSettingsAsync(CancellationToken cancellationToken = default);

    Task<Domain.Network.NetworkSettings> GetNetworkSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads only the facts needed to decide whether an identity may access an unconfigured server.</summary>
    Task<ServerSetupAccess?> GetServerSetupAccessAsync(CancellationToken cancellationToken = default);

    /// <summary>Serializes connection admission and initial ownership against the durable singleton settings.</summary>
    Task<ServerSettings?> GetConnectionSettingsAsync(CancellationToken cancellationToken = default);

    Task RunInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default);

    Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default);

    Task RenameServerAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Minimal server state needed for the initial setup admission check.</summary>
public sealed record ServerSetupAccess(bool SetupCompleted, Guid? CreatorUserId);
