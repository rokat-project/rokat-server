using System.Data;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Shares a pooled MariaDB connection across sequential queries without owning an already open connection.</summary>
public sealed class DatabaseConnectionLease(RokatDbContext database) : IAsyncDisposable
{
    public static async ValueTask<DatabaseConnectionLease?> OpenAsync(RokatDbContext database,
        CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        if (connection is not MySqlConnection || connection.State == ConnectionState.Open) return null;
        await database.Database.OpenConnectionAsync(cancellationToken);
        return new DatabaseConnectionLease(database);
    }

    public ValueTask DisposeAsync()
    {
        return new ValueTask(database.Database.CloseConnectionAsync());
    }
}
