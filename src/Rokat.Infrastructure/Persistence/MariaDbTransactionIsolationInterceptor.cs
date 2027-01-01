using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MySqlConnector;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Keeps ordinary mutations on fresh committed reads while explicit snapshots retain repeatable-read isolation.</summary>
internal sealed class MariaDbTransactionIsolationInterceptor : DbTransactionInterceptor
{
    public static MariaDbTransactionIsolationInterceptor Instance { get; } = new();

    public override InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection,
        TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        return !result.HasResult && connection is MySqlConnection &&
               eventData.IsolationLevel == IsolationLevel.Unspecified
            ? InterceptionResult<DbTransaction>.SuppressWithResult(
                connection.BeginTransaction(IsolationLevel.ReadCommitted))
            : result;
    }

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
        TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        return !result.HasResult && connection is MySqlConnection &&
               eventData.IsolationLevel == IsolationLevel.Unspecified
            ? InterceptionResult<DbTransaction>.SuppressWithResult(
                await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
            : result;
    }
}
