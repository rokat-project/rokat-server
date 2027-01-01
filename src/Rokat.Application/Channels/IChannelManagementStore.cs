namespace Rokat.Application.Channels;

/// <summary>Persistence boundary for authorized channel structure changes.</summary>
public interface IChannelManagementStore
{
    Task<TextChannelRecord> CreateAsync(CreateChannelCommand command, CancellationToken cancellationToken = default);
    Task<TextChannelRecord> CreateAnnouncementAsync(CreateChannelCommand command,
        CancellationToken cancellationToken = default);
    Task<TextChannelRecord> UpdateAsync(UpdateChannelCommand command, CancellationToken cancellationToken = default);

    Task<TextChannelRecord> SetArchivedAsync(Guid actorId, Guid channelId, long expectedVersion, bool archived,
        Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default);

    Task SetStartTextChannelAsync(Guid actorId, Guid? channelId,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default);
}
