namespace Rokat.Application.Security;

using Contracts;

/// <summary>Tracks live realtime connections so administrative revocation can close them after commit.</summary>
public interface IRealtimeConnectionRegistry
{
    bool IsSessionConnected(Guid sessionId);
    Guid? ActiveNotificationDevice(Guid userId, IReadOnlySet<Guid> eligibleSessions, DateTimeOffset now);
    Task DisconnectSessionAsync(Guid sessionId, string reason, CancellationToken cancellationToken = default);

    /// <summary>Invalidates the profile's list of registered notification destinations.</summary>
    Task NotifyDeviceListChangedAsync(Guid userId);

    /// <summary>Sends a best-effort moderation notice to a user's currently connected sessions.</summary>
    Task NotifyModerationAsync(Guid userId, MemberModerationNotice notice,
        CancellationToken cancellationToken = default);

    /// <summary>Sends a best-effort moderation notice to the exact sessions selected by a committed operation.</summary>
    Task NotifyModerationSessionsAsync(IReadOnlyCollection<Guid> sessionIds, MemberModerationNotice notice,
        CancellationToken cancellationToken = default);
}
