namespace Rokat.Application.Media;

/// <summary>Validates a concrete, live in-memory admission before an SFU signaling connection is established.</summary>
public interface IMediaSignalingAdmissionStore
{
    Task<MediaSignalingAccess> AuthorizeSignalingAsync(string identity, string roomName,
        CancellationToken cancellationToken = default);

    /// <summary>Applies current publication rules after the SFU peer attaches and before its first command.</summary>
    Task SynchronizePeerAsync(string identity, string roomName, string connectionId,
        CancellationToken cancellationToken = default);
}
