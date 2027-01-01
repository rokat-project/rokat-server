using Rokat.Application.Channels;
using Rokat.Application.Security;

namespace Rokat.Application.Media;

/// <summary>Creates an immediately admitted temporary voice room and removes its runtime and stored state.</summary>
public interface ITemporaryRoomStore
{
    Task<(TextChannelRecord Channel, MediaSessionAccess Access)> CreateTemporaryAsync(SessionPrincipal principal,
        Guid requestId, string name, CancellationToken cancellationToken = default);

    Task<(TextChannelRecord Channel, MediaSessionAccess Access)> CreateTemporaryWithTransferAsync(
        SessionPrincipal principal, Guid requestId, string name, Guid expectedExistingSessionId,
        CancellationToken cancellationToken = default);

    Task DeleteTemporaryAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken = default);
}
