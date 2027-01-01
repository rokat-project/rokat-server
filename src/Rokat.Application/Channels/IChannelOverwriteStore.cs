namespace Rokat.Application.Channels;

/// <summary>Persistence boundary for channel role overwrites.</summary>
public interface IChannelOverwriteStore
{
    Task<ChannelOverwriteRecord> UpsertAsync(Guid actorId, Guid channelId, Guid roleId, ChannelPermission allow,
        ChannelPermission deny, long expectedVersion = 0,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid actorId, Guid channelId, Guid roleId, long expectedVersion,
        Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default);
}
