using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Appends MariaDB bot resource events after the other writes and before their transaction commits.</summary>
internal sealed class BotResourceCommitObserver : DbTransactionInterceptor
{
    public static readonly BotResourceCommitObserver Instance = new();
    private const int BatchSize = 64;

    // The negative key is outside replay. Retention uses its ResourceVersion for the last removed sequence.
    internal const string JournalRowSql = """
        INSERT INTO `BotResourceEvents`
            (`Sequence`, `EventId`, `Category`, `ScopeId`, `ResourceId`, `ResourceVersion`, `Change`, `OccurredAt`)
        VALUES (-1, '00000000-0000-0000-0000-000000000000', '',
            '00000000-0000-0000-0000-000000000000', '00000000-0000-0000-0000-000000000000', 0, '', 0)
        """;
    internal const string LockJournalSql = JournalRowSql + " ON DUPLICATE KEY UPDATE `Sequence` = `Sequence`";

    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData,
        InterceptionResult result)
    {
        if (result.IsSuppressed || eventData.Context is not RokatDbContext database ||
            database.PendingBotResourceEventsFor(eventData.TransactionId) is not { Count: > 0 } pending) return result;

        database.Database.ExecuteSqlRaw(LockJournalSql);
        foreach (var batch in pending.Chunk(BatchSize))
        {
            var (sql, arguments) = CreateInsert(batch);
            database.Database.ExecuteSqlRaw(sql, arguments);
        }

        return result;
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (result.IsSuppressed || eventData.Context is not RokatDbContext database ||
            database.PendingBotResourceEventsFor(eventData.TransactionId) is not { Count: > 0 } pending) return result;

        await database.Database.ExecuteSqlRawAsync(LockJournalSql, cancellationToken);
        foreach (var batch in pending.Chunk(BatchSize))
        {
            var (sql, arguments) = CreateInsert(batch);
            await database.Database.ExecuteSqlRawAsync(sql, arguments, cancellationToken);
        }

        return result;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        ClearPending(eventData);

    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ClearPending(eventData);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        ClearPending(eventData);

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ClearPending(eventData);
        return Task.CompletedTask;
    }

    private static void ClearPending(TransactionEndEventData data)
    {
        if (data.Context is RokatDbContext database) database.ClearBotResourceEventsFor(data.TransactionId);
    }

    private static (string Sql, List<object> Arguments) CreateInsert(BotResourceEvent[] batch)
    {
        var sql = new StringBuilder("""
            INSERT INTO `BotResourceEvents`
                (`EventId`, `Category`, `ScopeId`, `ResourceId`, `ResourceVersion`, `Change`, `OccurredAt`)
            VALUES
            """);
        const int fields = 7;
        var arguments = new List<object>(batch.Length * fields);
        foreach (var item in batch)
        {
            if (arguments.Count > 0) sql.Append(',');
            sql.Append(" (");
            for (var field = 0; field < fields; field++)
            {
                if (field > 0) sql.Append(", ");
                sql.Append('{').Append(arguments.Count + field).Append('}');
            }
            sql.Append(')');
            arguments.Add(item.EventId);
            arguments.Add(item.Category);
            arguments.Add(item.ScopeId);
            arguments.Add(item.ResourceId);
            arguments.Add(item.ResourceVersion);
            arguments.Add(item.Change);
            arguments.Add(item.OccurredAt.ToUnixTimeMilliseconds());
        }

        // A commit retry can reuse a previously appended event identity within the same transaction.
        sql.Append(" ON DUPLICATE KEY UPDATE `EventId` = `EventId`");
        return (sql.ToString(), arguments);
    }
}
