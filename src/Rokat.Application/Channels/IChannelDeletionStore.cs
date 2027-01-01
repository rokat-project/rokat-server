using Rokat.Application.Security;

namespace Rokat.Application.Channels;

/// <summary>Removes a permanent channel inside an authorized transaction.</summary>
public interface IChannelDeletionStore
{
    Task<TextChannelKind?> DeleteAsync(SessionPrincipal actor, Guid channelId, long expectedVersion,
        CancellationToken ct);
}

/// <summary>Invalidates transient subscriptions after a permanent channel deletion.</summary>
public interface IManagedChannelDeletionNotifier
{
    Task DeletedAsync(Guid channelId, TextChannelKind kind, CancellationToken ct);
}
