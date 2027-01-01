using Rokat.Application.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Filters stale connections from a publication's current session admission.</summary>
internal static class RealtimeAudienceConnections
{
    internal static IEnumerable<ChannelSubscriber> Current(ChannelSubscriptionRegistry subscriptions,
        IEnumerable<ChannelSubscriber> candidates, RealtimeAudienceAdmission admission)
    {
        foreach (var subscriber in candidates)
        {
            if (admission.UsableSessions.Contains(new RealtimeAudienceSession(subscriber.SessionId,
                    subscriber.UserId)))
            {
                yield return subscriber;
                continue;
            }

            subscriptions.Remove(subscriber.ConnectionId);
        }
    }
}
