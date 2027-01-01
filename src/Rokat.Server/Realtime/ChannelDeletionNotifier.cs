using Microsoft.AspNetCore.SignalR;
using Rokat.Application.Bots;
using Rokat.Application.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Forgets deleted channel subscriptions and delivers a payload-free tombstone to current authenticated sessions.</summary>
public sealed class ChannelDeletionNotifier(
    IServiceScopeFactory scopes,
    ChannelSubscriptionRegistry subscriptions,
    IHubContext<AppHub, IAppClient> hub) : ITemporaryRoomDeletionNotifier, IBotChannelDeletionNotifier, IForumDeletionNotifier,
    IManagedChannelDeletionNotifier
{
    public Task DeletedAsync(Guid channelId, TextChannelKind kind, CancellationToken ct)
    {
        var type = kind switch
        {
            TextChannelKind.Text => ChannelType.Text,
            TextChannelKind.Voice => ChannelType.Voice,
            TextChannelKind.Category => ChannelType.Category,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return PublishAsync(channelId, [channelId], type, false, ct);
    }

    public Task DeletedAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        return PublishAsync(channelId, [channelId], ChannelType.Voice, true, cancellationToken);
    }

    public Task DeletedAsync(Guid forumId, IReadOnlyList<Guid> removedScopes, CancellationToken ct)
    {
        return PublishAsync(forumId, removedScopes, ChannelType.Forum, false, ct);
    }

    public Task DeletedAsync(Guid channelId, string channelType, CancellationToken ct)
    {
        var type = Enum.TryParse<ChannelType>(channelType, out var parsed) ? parsed : ChannelType.Text;
        return PublishAsync(channelId, [channelId], type, false, ct);
    }

    private async Task PublishAsync(Guid channelId, IReadOnlyList<Guid> removedScopes, ChannelType type,
        bool temporary, CancellationToken cancellationToken)
    {
        foreach (var id in removedScopes) subscriptions.ForgetChannel(id);
        var candidates = subscriptions.GetRegisteredConnections();
        if (candidates.Count == 0) return;

        await using var scope = scopes.CreateAsyncScope();
        var audience = scope.ServiceProvider.GetRequiredService<RealtimeAudienceService>();
        var admission = await audience.CheckAsync(
            (RealtimeAudienceSession[])[.. candidates.Select(connection => new RealtimeAudienceSession(connection.SessionId, connection.UserId))], [], cancellationToken);
        var recipients = RealtimeAudienceConnections.Current(subscriptions, candidates, admission)
            .Select(connection => connection.ConnectionId).ToList();

        if (recipients.Count == 0) return;
        var tombstone = new ManagedChannelDto(channelId, string.Empty, type, null, 0, true,
            long.MaxValue, IsTemporary: temporary);
        await hub.Clients.Clients(recipients).ChannelEvent(new ChannelEventDto(Guid.NewGuid(), channelId, long.MaxValue,
            ChannelEventType.ChannelChanged, null, tombstone)).WaitAsync(cancellationToken);
    }
}
