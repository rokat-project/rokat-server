namespace Rokat.Application.Channels;

/// <summary>Validates and applies channel-specific role permission overwrites.</summary>
public sealed class ChannelOverwriteService(IChannelOverwriteStore store)
{
    public async Task<ChannelOverwriteRecord> UpsertAsync(Guid actorId, Guid channelId, Guid roleId,
        ChannelPermission allow, ChannelPermission deny, long expectedVersion = 0,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await store.UpsertAsync(actorId, channelId, roleId, allow, deny, expectedVersion, cancellationToken: cancellationToken);
        }
        catch (ArgumentException exception)
        {
            throw new TextChannelException("OverwriteInvalid", exception.Message, exception);
        }
    }

    public Task DeleteAsync(Guid actorId, Guid channelId, Guid roleId, long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        return store.DeleteAsync(actorId, channelId, roleId, expectedVersion, cancellationToken: cancellationToken);
    }
}
