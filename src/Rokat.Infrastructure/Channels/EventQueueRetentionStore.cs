using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Expires bounded replay prefixes including stuck undelivered notifications while retaining the channel high-water sequence.</summary>
public sealed class EventQueueRetentionStore(RokatDbContext database)
{
    public async Task<int> PurgeAsync(DateTimeOffset now, int batchSize = 128,
        CancellationToken cancellationToken = default)
    {
        if (batchSize <= 0) return 0;
        batchSize = Math.Min(batchSize, 128);
        using var delivery = await TextEventDeliveryGate.EnterAsync(cancellationToken);
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var days = await database.ServerSettings.AsNoTracking().Select(x => (int?)x.ServiceRetentionDays)
            .SingleOrDefaultAsync(cancellationToken) ?? 1;
        var cutoff = DataRetentionPolicy.Cutoff(now, days);
        var ids = await TextEventRetentionPrefix.SelectAsync(database, now, cutoff, batchSize,
            preservePending: false, preserveStaged: false, cancellationToken);
        var removed = ids.Length == 0
            ? 0
            : await database.EventLog.Where(x => ids.Contains(x.EventId))
                .ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        database.DetachRemovedEvents([.. ids]);
        return removed;
    }
}
