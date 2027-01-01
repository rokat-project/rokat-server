using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Coalesces renewed leases into one private event per channel after fresh session and permission admission.</summary>
public sealed class ChannelPresenceDispatcher(
    ChannelSubscriptionRegistry subscriptions,
    RealtimeAudienceService audience,
    IHubContext<AppHub, IAppClient> hub,
    ILogger<ChannelPresenceDispatcher>? logger = null,
    Rokat.Application.Bots.BotUpdateSignal? botUpdates = null)
{
    private const int ChannelBatchSize = 128;

    private readonly ILogger<ChannelPresenceDispatcher> _diagnostics =
        logger ?? NullLogger<ChannelPresenceDispatcher>.Instance;

    public async Task<int> DispatchAsync(HashSet<Guid>? dispatchedChannels = null,
        CancellationToken cancellationToken = default)
    {
        var changes = subscriptions.CapturePresenceChanges(ChannelBatchSize, dispatchedChannels);
        if (changes.Count == 0) return 0;
        botUpdates?.Notify();
        var channels = changes.ToDictionary(change => change.ChannelId,
            change => subscriptions.GetSubscribers(change.ChannelId));
        var candidates = channels.Values.SelectMany(channel => channel)
            .Select(connection => new RealtimeAudienceSession(connection.SessionId, connection.UserId))
            .ToHashSet();
        var permissionPairs = channels.SelectMany(channel => channel.Value.Select(subscriber =>
                (subscriber.UserId, ChannelId: channel.Key)))
            .Distinct().ToArray();
        var admission = await audience.CheckSparseAsync(candidates, permissionPairs, cancellationToken);
        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Failed channels retry in the next window, leaving later batches runnable in this window.
            dispatchedChannels?.Add(change.ChannelId);
            var clients = new List<string>();
            var participants = new Dictionary<Guid, ChannelParticipantDto>();
            foreach (var subscriber in ChannelPresenceParticipants.Admit(subscriptions,
                         channels[change.ChannelId], admission, change.ChannelId))
            {
                clients.Add(subscriber.ConnectionId);
                if (!change.Users.ContainsKey(subscriber.UserId)) continue;
                ChannelPresenceParticipants.Merge(participants, subscriber, admission);
            }

            try
            {
                if (clients.Count > 0 && participants.Count > 0)
                    await hub.Clients.Clients(clients).ChannelParticipantsChanged(
                        new ChannelParticipantsChanged(change.ChannelId, (ChannelParticipantDto[])[.. participants.Values]));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(_diagnostics, exception, "ChannelParticipantDelivery");
                continue;
            }

            subscriptions.AcknowledgePresenceChange(change);
        }

        return changes.Count;
    }
}
