using Rokat.Application.Security;

namespace Rokat.Application.Media;

/// <summary>Owns process-local media admissions and reconciles persistent rules with actual SFU participants.</summary>
public interface IMediaSessionStore
{
    Task<MediaSessionAccess> EnterAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken = default);

    /// <summary>Checks that a login may still resume this admission without replacing another owner.</summary>
    Task<MediaSessionAccess> RecoverAsync(SessionPrincipal principal, Guid channelId, Guid previousSessionId,
        CancellationToken cancellationToken = default);

    Task<MediaSessionAccess> TransferAsync(SessionPrincipal principal, Guid channelId,
        Guid expectedExistingSessionId, CancellationToken cancellationToken = default);

    Task LeaveAsync(SessionPrincipal principal, Guid sessionId, CancellationToken cancellationToken = default);

    Task SetPlaybackStateAsync(SessionPrincipal principal, Guid sessionId, bool deafened,
        string? watchingScreenIdentity,
        CancellationToken cancellationToken = default);

    Task<MediaSessionStatus> GetStatusAsync(SessionPrincipal principal, Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the channel of the caller's currently connected media admission, after rechecking it.</summary>
    Task<Guid?> GetCurrentChannelAsync(SessionPrincipal principal, CancellationToken cancellationToken = default);

    Task<MediaSessionDeviceInfo?> GetCurrentSessionAsync(SessionPrincipal principal,
        CancellationToken cancellationToken = default);

    Task ReconcileAsync(CancellationToken cancellationToken = default);
    Task ReconcileChannelAsync(Guid channelId, CancellationToken cancellationToken = default);
    Task CloseAllAsync(CancellationToken cancellationToken = default);
    Task RevokeForKickAsync(IReadOnlyCollection<Guid> authSessionIds, CancellationToken cancellationToken = default);
    Task RevokeForBanAsync(IReadOnlyCollection<Guid> authSessionIds, CancellationToken cancellationToken = default);
}
