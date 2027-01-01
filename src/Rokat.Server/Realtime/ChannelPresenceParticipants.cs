using Rokat.Application.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Applies publication-local presence admission and merges a profile's longest remaining lease.</summary>
internal static class ChannelPresenceParticipants
{
    internal static IEnumerable<ChannelSubscriber> Admit(ChannelSubscriptionRegistry subscriptions,
        IEnumerable<ChannelSubscriber> candidates, RealtimeAudienceAdmission admission, Guid channelId)
    {
        foreach (var subscriber in RealtimeAudienceConnections.Current(subscriptions, candidates, admission))
        {
            if (!admission.GetPermissions(subscriber.UserId, channelId).CanRead)
            {
                subscriptions.Unsubscribe(subscriber.ConnectionId, channelId);
                continue;
            }

            yield return subscriber;
        }
    }

    internal static void Merge(Dictionary<Guid, ChannelParticipantDto> participants, ChannelSubscriber subscriber,
        RealtimeAudienceAdmission admission)
    {
        if (participants.TryGetValue(subscriber.UserId, out var previous) &&
            previous.ExpiresAt >= subscriber.ExpiresAt) return;
        participants[subscriber.UserId] = new ChannelParticipantDto(subscriber.UserId,
            admission.DisplayNames.GetValueOrDefault(subscriber.UserId) ?? string.Empty, subscriber.ExpiresAt);
    }
}
