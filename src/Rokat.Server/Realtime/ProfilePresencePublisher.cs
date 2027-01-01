using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Realtime;

/// <summary>Publishes recoverable profile and directory invalidations to currently authenticated server members.</summary>
public sealed class ProfilePresencePublisher(
    IHubContext<AppHub, IAppClient> hub,
    ProfilePresenceAudience audience,
    RokatDbContext database,
    Rokat.Application.Bots.BotUpdateSignal? botUpdates = null)
{
    public async Task PublishAsync(ProfileChanged change, CancellationToken cancellationToken = default)
    {
        botUpdates?.Notify();
        var recipients = await audience.GetRecipientsAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (recipients.Count > 0) await hub.Clients.Clients(recipients).ProfileChanged(change);
    }

    public async Task PublishAsync(MemberPresenceChanged change, CancellationToken cancellationToken = default)
    {
        var recipients = await audience.GetRecipientsAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (recipients.Count > 0) await hub.Clients.Clients(recipients).MemberPresenceChanged(change);
    }

    public async Task PublishAsync(GameActivityChanged change, CancellationToken cancellationToken = default)
    {
        if (change.Activity is not null && await database.Users.AsNoTracking().AnyAsync(
                user => user.Id == change.UserId && user.PresencePreference == PresencePreference.Invisible,
                cancellationToken))
            change = change with { Activity = null };
        var recipients = await audience.GetRecipientsAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (recipients.Count > 0) await hub.Clients.Clients(recipients).GameActivityChanged(change);
    }
}
