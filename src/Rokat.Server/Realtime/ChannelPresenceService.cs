using Rokat.Application.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Builds transient participant snapshots using current session validity and channel permissions for every identity.</summary>
public sealed class ChannelPresenceService(
    ChannelSubscriptionRegistry subscriptions,
    RealtimeAudienceService audience,
    TextChannelService channels)
{
    public async Task<ChannelParticipantsResponse> GetAsync(Guid requesterId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await TryGetAsync(requesterId, channelId, cancellationToken)
               ?? throw new TextChannelException(ApiErrorCodes.Forbidden, "The channel is not readable.");
    }

    /// <summary>Returns no snapshot when the requester cannot read this channel's presence.</summary>
    internal async Task<ChannelParticipantsResponse?> TryGetAsync(Guid requesterId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        var channel = await channels.GetChannelAsync(requesterId, channelId, cancellationToken);
        if (channel is not { SupportsSubscriptions: true, CanRead: true })
            return null;
        var participants = new Dictionary<Guid, ChannelParticipantDto>();
        var candidates = subscriptions.GetSubscribers(channelId);
        var admission = await audience.CheckAsync(
            (RealtimeAudienceSession[])[.. candidates.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))],
            [channelId], cancellationToken);
        foreach (var subscriber in ChannelPresenceParticipants.Admit(subscriptions, candidates, admission, channelId))
            ChannelPresenceParticipants.Merge(participants, subscriber, admission);

        return new ChannelParticipantsResponse(channelId, (ChannelParticipantDto[])[.. participants.Values.OrderBy(x => x.DisplayName, StringComparer.CurrentCulture)]);
    }
}
