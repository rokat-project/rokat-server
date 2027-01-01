using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Starts explicitly read-only SQLite snapshots lazily while preserving EF's transaction ownership and observers.</summary>
internal sealed class SqliteReadSnapshotTransactionInterceptor : DbTransactionInterceptor
{
    public static SqliteReadSnapshotTransactionInterceptor Instance { get; } = new();

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
        TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        if (result.HasResult || connection is not SqliteConnection sqlite ||
            eventData.Context is not RokatDbContext { IsReadSnapshotRequested: true })
            return ValueTask.FromResult(result);

        cancellationToken.ThrowIfCancellationRequested();
        // Serializable BEGIN DEFERRED keeps one snapshot after the first SELECT.
        // BEGIN IMMEDIATE remains the default for every mutation and metrics barrier.
        result = InterceptionResult<DbTransaction>.SuppressWithResult(
            sqlite.BeginTransaction(eventData.IsolationLevel, true));

        return ValueTask.FromResult(result);
    }
}
