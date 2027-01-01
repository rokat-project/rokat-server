using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Removes an emoji publication and invalidates forum defaults in the caller's mutation transaction.</summary>
internal static class ServerEmojiRemoval
{
    internal static async Task ApplyAsync(RokatDbContext database, ServerEmoji emoji, long expectedVersion,
        DateTimeOffset now, CancellationToken ct)
    {
        ChannelRuleErrors.Apply(() => emoji.Delete(expectedVersion, now));
        var key = $":server:{emoji.Id:N}:";
        foreach (var settings in await database.ForumSettings.Where(x => x.DefaultReactionEmoji == key)
                     .OrderBy(x => x.ForumId).ToArrayAsync(ct))
        {
            ChannelRuleErrors.Apply(() => settings.Update(settings.Guidelines, settings.DefaultSortOrder, null,
                settings.DefaultAutoArchiveMinutes, settings.Version, settings.AvailableTags));
            await database.LockChannelSequenceAsync(settings.ForumId, ct);
            var forum = await database.Channels.SingleAsync(x => x.Id == settings.ForumId, ct);
            SqliteChannelEventWriter.Append(database, forum, ChannelEventType.ChannelChanged);
        }
    }
}
