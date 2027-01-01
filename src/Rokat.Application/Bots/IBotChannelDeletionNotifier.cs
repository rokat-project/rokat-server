namespace Rokat.Application.Bots;

/// <summary>Invalidates transient subscriptions and publishes an inert channel tombstone after a bot's committed deletion.</summary>
public interface IBotChannelDeletionNotifier
{
    Task DeletedAsync(Guid channelId, string channelType, CancellationToken cancellationToken);
}
