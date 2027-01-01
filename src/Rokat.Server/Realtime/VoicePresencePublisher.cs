using Microsoft.AspNetCore.SignalR;

namespace Rokat.Server.Realtime;

/// <summary>Delivers inert ephemeral room invalidations only to connections with current visibility.</summary>
public sealed class VoicePresencePublisher(
    IHubContext<AppHub, IAppClient> hub,
    VoicePresenceAudience audience,
    Rokat.Application.Bots.BotUpdateSignal? botUpdates = null)
{
    public async Task PublishAsync(VoicePresenceChanged change, CancellationToken cancellationToken = default)
    {
        botUpdates?.Notify();
        var recipients = await audience.GetRecipientsAsync(change.ChannelId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (recipients.Count > 0) await hub.Clients.Clients(recipients).VoicePresenceChanged(change);
    }
}
