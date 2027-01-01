using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Writes durable news projections in the same transaction as the chat activity that caused them.</summary>
internal static class NewsChatEvents
{
    public static async Task AppendMessageCreatedAsync(RokatDbContext database, Message message,
        ChannelType channelType, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken,
        Guid? selectedNewsSelectionId = null, bool selectionResolved = false)
    {
        if (channelType == ChannelType.Text)
        {
            var selectionId = selectionResolved
                ? selectedNewsSelectionId
                : await database.NewsChannelSettings
                    .AsNoTracking().Where(item => item.Id == 1 && item.ChannelId == message.ChannelId)
                    .Select(item => (Guid?)item.SelectionId).SingleOrDefaultAsync(cancellationToken);
            if (selectionId.HasValue)
                database.NewsActivities.Add(new NewsActivity(occurredAtUtc, message.ChannelId, message.Id,
                    selectionId.Value));
        }
    }
}
