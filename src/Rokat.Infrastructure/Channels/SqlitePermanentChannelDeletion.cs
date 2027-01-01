using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Removes a channel's dependent state after the caller has checked access and version.</summary>
internal sealed class SqlitePermanentChannelDeletion(RokatDbContext database)
{
    public async Task DeleteAsync(Channel channel, DateTimeOffset now, CancellationToken ct)
    {
        var id = channel.Id;
        await new SqliteChannelMessageDeletion(database).DeleteAsync([id],
            MessageCommandReceiptScope.Channel, clearIncomingReplies: true, preserveEventScope: null, ct);
        await database.MediaRestrictions.Where(item => item.ChannelId == id).ExecuteDeleteAsync(ct);
        foreach (var upload in await database.FileUploads.Where(item => item.ChannelId == id).ToArrayAsync(ct))
            upload.RetireFromDeletedChannel(id, now);
        foreach (var invocation in await database.BotInteractions.Where(item => item.ChannelId == id).ToArrayAsync(ct))
            invocation.Cancel();
        var settings = await database.ServerSettings.SingleAsync(ct);
        if (settings.StartTextChannelId == id) settings.SetStartTextChannel(null);
        var news = await database.NewsChannelSettings.SingleOrDefaultAsync(item => item.ChannelId == id, ct);
        news?.Select(null);
        // Bulk deletes above bypass EF's tracker. Discard stale dependents before removing
        // their required principal, including events tracked by an earlier channel creation.
        foreach (var entry in database.ChangeTracker.Entries<EventLog>().Where(entry => entry.Entity.ScopeId == id)
                     .ToArray()) entry.State = EntityState.Detached;
        foreach (var entry in database.ChangeTracker.Entries<Message>().Where(entry => entry.Entity.ChannelId == id)
                     .ToArray()) entry.State = EntityState.Detached;
        foreach (var entry in database.ChangeTracker.Entries<MediaRestriction>()
                     .Where(entry => entry.Entity.ChannelId == id).ToArray()) entry.State = EntityState.Detached;
        database.Channels.Remove(channel);
    }
}
