namespace Rokat.Application.Channels;

/// <summary>Invalidates connected clients and transient subscriptions after a temporary room is permanently removed.</summary>
public interface ITemporaryRoomDeletionNotifier
{
    Task DeletedAsync(Guid channelId, CancellationToken cancellationToken = default);
}
