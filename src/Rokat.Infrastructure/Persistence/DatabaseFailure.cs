using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Classifies provider failures by numeric codes without relying on localized or sensitive exception messages.</summary>
public static class DatabaseFailure
{
    public static bool IsWriteConflict(Exception exception)
    {
        return exception switch
        {
            SqliteException { SqliteErrorCode: 5 or 6 } => true,
            MySqlException { Number: 1205 or 1213 } => true,
            _ => exception.InnerException is { } inner && IsWriteConflict(inner)
        };
    }
}
