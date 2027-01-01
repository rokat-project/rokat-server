using Rokat.Application.Channels;
using ChannelPermission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Realtime;

/// <summary>Rechecks durable access sessions and current channel visibility before voice invalidations are delivered.</summary>
public sealed class VoicePresenceAudience(ChannelSubscriptionRegistry subscriptions, RealtimeAudienceService audience)
{
    public async Task<IReadOnlyList<string>> GetRecipientsAsync(Guid channelId,
        CancellationToken cancellationToken = default)
    {
        var candidates = subscriptions.GetSeenSubscribers(channelId);
        var admission = await audience.CheckAsync(
            (RealtimeAudienceSession[])[.. candidates.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))],
            [channelId], cancellationToken);
        return (List<string>)[.. RealtimeAudienceConnections.Current(subscriptions, candidates, admission)
            .Where(connection => admission.GetPermissions(connection.UserId, channelId).Has(ChannelPermission.ViewChannel))
            .Select(connection => connection.ConnectionId)];
    }
}
