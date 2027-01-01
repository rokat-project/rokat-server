using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Reads fair ordered text event prefixes and updates durable delivery state in bounded batches.</summary>
public sealed class SqliteTextEventOutboxStore(RokatDbContext database) : ITextEventOutboxStore
{
    private const int MaximumBatchSize = 128;
    private const int IdBatchSize = 128;
    private const string ScopeHeadQueryStart = """
        SELECT `candidate`.* FROM `EventLog` `candidate`
        JOIN (
          SELECT `previous`.`ScopeId`, MIN(`previous`.`ScopeSequence`) AS `ScopeSequence`
          FROM `OutboxEntries` `earlier`
          JOIN `EventLog` `previous` ON `previous`.`EventId` = `earlier`.`EventId`
        """;

    private const string ScopeHeadQueryEnd = """
          GROUP BY `previous`.`ScopeId`
        ) `head` ON `head`.`ScopeId` = `candidate`.`ScopeId`
          AND `head`.`ScopeSequence` = `candidate`.`ScopeSequence`
        JOIN `OutboxEntries` `pending` ON `pending`.`EventId` = `candidate`.`EventId`
        WHERE `pending`.`NextAttemptAt` <=
        """;

    public async Task<IReadOnlyList<PendingTextEventRecord>> GetDueAsync(DateTimeOffset now, int limit,
        TextEventOutboxCursor cursor, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        limit = Math.Min(limit, MaximumBatchSize);
        var dueAt = now.ToUniversalTime();
        var excludedScopes = cursor.ExcludedScopeIds.ToArray();
        var heads = await GetScopePageAsync(dueAt, limit, cursor.LastScopeId, excludedScopes, null, cancellationToken);
        if (heads.Count == 0) return [];

        var serviceDays = await database.ServerSettings.AsNoTracking().Select(x => (int?)x.ServiceRetentionDays)
            .SingleOrDefaultAsync(cancellationToken) ?? 1;
        var cutoff = DataRetentionPolicy.Cutoff(dueAt, serviceDays);
        var pageWasFull = heads.Count == limit;
        if (heads.RemoveAll(row => row.Event.ExpiresAt <= dueAt && row.Event.CreatedAt < cutoff) > 0 && pageWasFull)
        {
            // The oldest pending event still blocks its suffix. Exclude expired heads before limiting the page.
            // Stored timestamps have millisecond precision. Round the exclusive bound up to keep the comparison exact.
            var remainder = cutoff.Ticks % TimeSpan.TicksPerMillisecond;
            if (remainder != 0) cutoff = cutoff.AddTicks(TimeSpan.TicksPerMillisecond - remainder);
            heads = await GetScopePageAsync(dueAt, limit, cursor.LastScopeId, excludedScopes, cutoff, cancellationToken);
        }
        if (heads.Count == 0) return [];

        // Every selected scope gets its first pending event before surplus capacity is filled.
        // Use database scope order throughout: MariaDB's native GUID ordering need not match Guid.CompareTo.
        cursor.LastScopeId = heads[^1].Event.ScopeId;
        var rows = new List<OutboxSelectionRow>(heads);
        if (heads.Count < limit)
        {
            var scopeIds = heads.Select(x => x.Event.ScopeId).ToArray();
            var headIds = heads.Select(x => x.Event.EventId).ToArray();
            var extras = await database.OutboxEntries.AsNoTracking()
                .Where(x => x.NextAttemptAt <= dueAt)
                .Join(database.EventLog.AsNoTracking(), outbox => outbox.EventId, entry => entry.EventId,
                    (outbox, entry) => new { outbox, entry })
                .Where(row =>
                    Enumerable.Contains(scopeIds, row.entry.ScopeId) &&
                    !Enumerable.Contains(headIds, row.entry.EventId))
                // A delayed earlier event blocks only the suffix of its own scope.
                .Where(row => !database.OutboxEntries.AsNoTracking().Any(previousOutbox =>
                    previousOutbox.NextAttemptAt > dueAt &&
                    database.EventLog.AsNoTracking().Any(previous => previous.EventId == previousOutbox.EventId &&
                                                                     previous.ScopeId == row.entry.ScopeId &&
                                                                     previous.ScopeSequence < row.entry.ScopeSequence)))
                .OrderBy(x => x.entry.ScopeId).ThenBy(x => x.entry.ScopeSequence)
                .Take(limit - heads.Count)
                .Select(row => new OutboxSelectionRow(row.outbox, row.entry))
                .ToListAsync(cancellationToken);
            rows.AddRange(extras);
        }

        var messageIds = rows.Select(x => x.Event.MessageId).OfType<Guid>().Distinct().ToArray();
        var messages = messageIds.Length == 0
            ? []
            : await database.Messages.AsNoTracking()
                .Where(x => Enumerable.Contains(messageIds, x.Id)).ToListAsync(cancellationToken);
        // The publisher checks current channel and forum history access before sending.
        // Reply sources are restricted to the same channel by the projection.
        var projected = await new SqliteTextMessageProjection(database).ProjectAsync(messages, null, cancellationToken,
            includeSharedReplyPreviews: true);
        var messageMap = projected.ToDictionary(x => x.MessageId);
        var activities = await ForumActivityPayload.ReadBatchAsync(database, rows.Select(row => row.Event),
            cancellationToken);
        var scopes = rows.GroupBy(x => x.Event.ScopeId).ToDictionary(x => x.Key,
            x => new Queue<OutboxSelectionRow>(x.OrderBy(row => row.Event.ScopeSequence)));
        var result = new List<PendingTextEventRecord>(rows.Count);
        while (result.Count < rows.Count)
            foreach (var head in heads)
            {
                if (!scopes[head.Event.ScopeId].TryDequeue(out var row)) continue;
                var message = row.Event.MessageId is { } messageId ? messageMap.GetValueOrDefault(messageId) : null;
                var activity = activities.GetValueOrDefault(row.Event.EventId);
                result.Add(new PendingTextEventRecord(row.Event.EventId,
                    SqliteTextChannelStore.MapEvent(row.Event, message, activity),
                    row.Outbox.Attempts));
            }

        return result;
    }

    private async Task<List<OutboxSelectionRow>> GetScopePageAsync(DateTimeOffset dueAt, int limit, Guid? afterScope,
        Guid[] excludedScopes, DateTimeOffset? retentionCutoff, CancellationToken cancellationToken)
    {
        var heads = await GetScopeHeadsAsync(dueAt, limit, afterScope, false, excludedScopes, retentionCutoff,
            cancellationToken);
        if (afterScope.HasValue && heads.Count < limit)
            heads.AddRange(await GetScopeHeadsAsync(dueAt, limit - heads.Count, afterScope, true, excludedScopes,
                retentionCutoff, cancellationToken));
        return heads;
    }

    private async Task<List<OutboxSelectionRow>> GetScopeHeadsAsync(DateTimeOffset dueAt, int limit,
        Guid? afterScope, bool wrap, Guid[] excludedScopes, DateTimeOffset? retentionCutoff,
        CancellationToken cancellationToken)
    {
        var dueMilliseconds = dueAt.ToUnixTimeMilliseconds();
        // Aggregate only pending rows using the outbox index. Comparing every candidate against old
        // delivered event history would make a small head page progressively slower as history grows.
        // Typed GUID parameters keep keyset comparisons in the same native order as the provider's ORDER BY.
        const string firstPage = ScopeHeadQueryStart + "\n" + ScopeHeadQueryEnd + " {0}";
        const string followingPage = ScopeHeadQueryStart + "\n  WHERE `previous`.`ScopeId` > {0}\n" +
                                     ScopeHeadQueryEnd + " {1}";
        const string wrappedPage = ScopeHeadQueryStart + "\n  WHERE `previous`.`ScopeId` <= {0}\n" +
                                   ScopeHeadQueryEnd + " {1}";
        var entries = afterScope is { } scope
            ? database.EventLog.FromSqlRaw(wrap ? wrappedPage : followingPage, scope, dueMilliseconds)
            : database.EventLog.FromSqlRaw(firstPage, dueMilliseconds);
        if (excludedScopes.Length > 0) entries = entries.Where(x => !Enumerable.Contains(excludedScopes, x.ScopeId));
        if (retentionCutoff is { } cutoff)
            entries = entries.Where(x => x.ExpiresAt == null || x.ExpiresAt > dueAt || x.CreatedAt >= cutoff);
        return await entries.AsNoTracking()
            .Join(database.OutboxEntries.AsNoTracking(), entry => entry.EventId, outbox => outbox.EventId,
                (entry, outbox) => new { entry, outbox })
            .OrderBy(x => x.entry.ScopeId).Take(limit)
            .Select(row => new OutboxSelectionRow(row.outbox, row.entry)).ToListAsync(cancellationToken);
    }

    public async Task MarkDeliveredAsync(IReadOnlyCollection<Guid> eventIds,
        CancellationToken cancellationToken = default)
    {
        // A staged entry has never been selected from the durable queue and cannot be acknowledged.
        var stagedIds = database.ChangeTracker.Entries<OutboxEntry>()
            .Where(x => x.State == EntityState.Added).Select(x => x.Entity.EventId).ToHashSet();
        var ids = eventIds.Where(x => x != Guid.Empty && !stagedIds.Contains(x)).Distinct().ToArray();
        if (ids.Length == 0) return;
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        foreach (var batch in ids.Chunk(IdBatchSize))
            await database.OutboxEntries.Where(x => Enumerable.Contains(batch, x.EventId))
                .ExecuteDeleteAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        // Detach only after commit so failed acknowledgements retain the whole retryable batch.
        database.DetachRemovedOutboxEntries([.. ids]);
    }

    public async Task RegisterFailureAsync(Guid eventId, DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken = default)
    {
        if (eventId == Guid.Empty) return;
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var snapshot = await database.OutboxEntries.AsNoTracking()
            .SingleOrDefaultAsync(x => x.EventId == eventId, cancellationToken);
        if (snapshot is not null)
        {
            var tracked = database.ChangeTracker.Entries<OutboxEntry>()
                .SingleOrDefault(x => x.Entity.EventId == eventId);
            if (tracked is null)
            {
                database.Attach(snapshot);
            }
            else
            {
                tracked.CurrentValues.SetValues(snapshot);
                tracked.OriginalValues.SetValues(snapshot);
                snapshot = tracked.Entity;
            }

            snapshot.RegisterFailure(nextAttemptAt);
            await database.SaveChannelChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private sealed record OutboxSelectionRow(OutboxEntry Outbox, EventLog Event);
}
