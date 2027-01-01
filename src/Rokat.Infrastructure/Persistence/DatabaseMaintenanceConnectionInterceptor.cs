using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Holds SQLite admission until the actual connection closes, including explicit transactions and readers.</summary>
public sealed class DatabaseMaintenanceConnectionInterceptor(DatabaseMaintenanceGate gate) : DbConnectionInterceptor
{
    private readonly ConcurrentDictionary<DbConnection, IDisposable> _connections = new();

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData,
        InterceptionResult result)
    {
        Hold(connection, gate.EnterConnectionAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult());
        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
        ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Hold(connection, await gate.EnterConnectionAsync(cancellationToken));
        return result;
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData)
    {
        Release(connection);
    }

    public override Task ConnectionFailedAsync(DbConnection connection, ConnectionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Release(connection);
        return Task.CompletedTask;
    }

    private void Hold(DbConnection connection, IDisposable lease)
    {
        if (!_connections.TryAdd(connection, lease))
        {
            lease.Dispose();
            return;
        }

        connection.StateChange += StateChanged;
    }

    private void StateChanged(object? sender, StateChangeEventArgs args)
    {
        if (args.CurrentState == ConnectionState.Closed && sender is DbConnection connection) Release(connection);
    }

    private void Release(DbConnection connection)
    {
        if (!_connections.TryRemove(connection, out var lease)) return;
        connection.StateChange -= StateChanged;
        lease.Dispose();
    }
}
