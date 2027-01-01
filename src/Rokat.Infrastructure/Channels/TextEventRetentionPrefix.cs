using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Selects a contiguous expired prefix per scope without creating replay gaps.</summary>
internal static class TextEventRetentionPrefix
{
    public static Task<Guid[]> SelectAsync(RokatDbContext database, DateTimeOffset now, DateTimeOffset cutoff,
        int batchSize, bool preservePending, bool preserveStaged, CancellationToken cancellationToken)
    {
        var nowMilliseconds = now.ToUnixTimeMilliseconds();
        var cutoffMilliseconds = cutoff.ToUnixTimeMilliseconds();
        var query = database.EventLog.FromSql($"""
                                               SELECT `candidate`.* FROM `EventLog` `candidate`
                                               LEFT JOIN `OutboxEntries` `pending` ON `pending`.`EventId` = `candidate`.`EventId`
                                               LEFT JOIN (
                                                 SELECT `previous`.`ScopeId`, MIN(`previous`.`ScopeSequence`) AS `FirstRetainedSequence`
                                                 FROM `EventLog` `previous`
                                                 LEFT JOIN `OutboxEntries` `previousOutbox` ON `previousOutbox`.`EventId` = `previous`.`EventId`
                                                 WHERE `previous`.`ExpiresAt` IS NULL OR `previous`.`ExpiresAt` > {nowMilliseconds}
                                                   OR `previous`.`CreatedAt` >= {cutoffMilliseconds}
                                                   OR ({preservePending} AND `previousOutbox`.`EventId` IS NOT NULL)
                                                 GROUP BY `previous`.`ScopeId`
                                               ) `retained` ON `retained`.`ScopeId` = `candidate`.`ScopeId`
                                               WHERE `candidate`.`ExpiresAt` <= {nowMilliseconds}
                                                 AND (NOT {preservePending} OR `pending`.`EventId` IS NULL)
                                                 AND `candidate`.`CreatedAt` < {cutoffMilliseconds}
                                                 AND (`retained`.`FirstRetainedSequence` IS NULL
                                                   OR `candidate`.`ScopeSequence` < `retained`.`FirstRetainedSequence`)
                                               """).AsNoTracking();
        // A staged outbox entry also pins its scope's suffix when pending events must be preserved.
        if (preserveStaged)
        {
            var stagedIds = database.ChangeTracker.Entries<OutboxEntry>()
                .Where(x => x.State == EntityState.Added).Select(x => x.Entity.EventId).ToArray();
            if (stagedIds.Length > 0)
                query = query.Where(candidate => !database.EventLog.Any(previous =>
                    stagedIds.Contains(previous.EventId) && previous.ScopeId == candidate.ScopeId &&
                    previous.ScopeSequence <= candidate.ScopeSequence));
        }
        return query.OrderBy(x => x.ScopeSequence).ThenBy(x => x.ScopeId)
            .Take(batchSize).Select(x => x.EventId).ToArrayAsync(cancellationToken);
    }
}
