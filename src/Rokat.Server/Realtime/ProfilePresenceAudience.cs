using Rokat.Application.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Rechecks durable server sessions before profile or member-directory invalidations are delivered.</summary>
public sealed class ProfilePresenceAudience(ChannelSubscriptionRegistry subscriptions, RealtimeAudienceService audience)
{
    public async Task<IReadOnlyList<string>> GetRecipientsAsync(CancellationToken cancellationToken = default)
    {
        var candidates = subscriptions.GetRegisteredConnections();
        var admission = await audience.CheckAsync(
            (RealtimeAudienceSession[])[.. candidates.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))],
            [], cancellationToken);
        return (List<string>)[.. RealtimeAudienceConnections.Current(subscriptions, candidates, admission)
            .Select(connection => connection.ConnectionId)];
    }
}
