using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Measures actual connection opens, including failed attempts, while leaving provider boundary handling unchanged.</summary>
internal sealed class DatabaseConnectionTimingInterceptor : DbConnectionInterceptor
{
    public static DatabaseConnectionTimingInterceptor Instance { get; } = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        RequestOperationTiming.Current?.Connection(eventData.Duration);
    }

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ConnectionOpened(connection, eventData);
        return Task.CompletedTask;
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData)
    {
        RequestOperationTiming.Current?.Connection(eventData.Duration);
    }

    public override Task ConnectionFailedAsync(DbConnection connection, ConnectionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ConnectionFailed(connection, eventData);
        return Task.CompletedTask;
    }
}
