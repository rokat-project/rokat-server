using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Initializes a new database and verifies the single supported schema.</summary>
public sealed class DatabaseSchemaManager(RokatDbContext database)
{
    public const int BaselineVersion = 1;

    /// <summary>Inspects the database without changing its contents.</summary>
    public async Task<DatabaseSchemaStatus> InspectAsync(CancellationToken cancellationToken)
    {
        await database.Database.OpenConnectionAsync(cancellationToken);
        try { return await InspectOpenAsync(cancellationToken); }
        finally { await database.Database.CloseConnectionAsync(); }
    }

    private async Task<DatabaseSchemaStatus> InspectOpenAsync(CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        var sqlite = database.Database.IsSqlite();
        var transaction = database.Database.CurrentTransaction?.GetDbTransaction();
        if (!sqlite && !await DatabaseSchemaInspector.HasTransactionalStorageAsync(connection, cancellationToken))
            return new DatabaseSchemaStatus(DatabaseSchemaStatus.Unsupported, null, BaselineVersion, "MariaDB requires InnoDB for all application tables and as its default storage engine.");
        var history = await HasHistoryAsync(connection, sqlite, transaction, cancellationToken);
        var objects = await DatabaseSchemaInspector.HasApplicationObjectsAsync(connection, sqlite, transaction, cancellationToken);
        if (!history && !objects)
            return new DatabaseSchemaStatus(DatabaseSchemaStatus.Empty, null, BaselineVersion, "The database is empty.");
        if (!history || !objects || !await DatabaseSchemaInspector.IsHistoryValidAsync(connection, sqlite, transaction, cancellationToken))
            return Unsupported();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT `Version`, `State` FROM `RokatSchemaHistory` ORDER BY `Version`";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !IsBaselineMarker(reader.GetValue(0)) ||
            reader.GetString(1) != "applied" || await reader.ReadAsync(cancellationToken))
            return Unsupported();
        await reader.DisposeAsync();
        return await DatabaseSchemaInspector.IsCurrentSchemaAsync(database, cancellationToken)
            ? new DatabaseSchemaStatus(DatabaseSchemaStatus.Current, BaselineVersion, BaselineVersion, "The database schema is current.")
            : Unsupported();

        DatabaseSchemaStatus Unsupported() => new(DatabaseSchemaStatus.Unsupported, null, BaselineVersion,
            "The database does not match the supported schema. Use a new database or restore a matching backup.");
    }

    /// <summary>Creates an empty installation or verifies the existing schema before startup.</summary>
    public async Task EnsureReadyAsync(CancellationToken cancellationToken)
    {
        await database.Database.OpenConnectionAsync(cancellationToken);
        var connection = database.Database.GetDbConnection();
        var sqlite = database.Database.IsSqlite();
        string? mariaLock = null;
        IDbContextTransaction? transaction = null;
        try
        {
            if (sqlite) transaction = await database.Database.BeginTransactionAsync(cancellationToken);
            else mariaLock = await AcquireMariaLockAsync(connection, cancellationToken);
            var status = await InspectOpenAsync(cancellationToken);
            if (status.Status == DatabaseSchemaStatus.Empty)
            {
                await database.Database.EnsureCreatedAsync(cancellationToken);
                if (!await DatabaseSchemaInspector.IsCurrentSchemaAsync(database, cancellationToken))
                    throw new InvalidOperationException("The newly created database does not match the expected schema.");
                await CreateHistoryAsync(connection, sqlite, transaction?.GetDbTransaction(), cancellationToken);
                await InsertBaselineAsync(connection, transaction?.GetDbTransaction(), cancellationToken);
            }
            else if (status.Status != DatabaseSchemaStatus.Current)
                throw new InvalidOperationException($"Database schema is not ready ({status.Status}). {status.Message}");
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            if (sqlite)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL;";
                if (await command.ExecuteScalarAsync(cancellationToken) is not ("wal" or "memory"))
                    throw new InvalidOperationException("The SQLite database requires write-ahead logging (WAL).");
            }
        }
        finally
        {
            if (transaction is not null) await transaction.DisposeAsync();
            if (mariaLock is not null) await ReleaseMariaLockAsync(connection, mariaLock);
            await database.Database.CloseConnectionAsync();
        }
    }
    // SQLite stores 64-bit integers, MariaDB stores 32-bit integers. Reject other values without rounding or overflow.
    private static bool IsBaselineMarker(object value) => value switch
    {
        long version => version == BaselineVersion,
        int version => version == BaselineVersion,
        _ => false
    };

    private static async Task<bool> HasHistoryAsync(DbConnection connection, bool sqlite, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var sql = sqlite
            ? "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name = @history"
            : "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @history AND TABLE_TYPE = 'BASE TABLE'";
        await using var command = DatabaseSchemaInspector.CreateCommand(connection, transaction, sql);
        DatabaseSchemaInspector.AddParameter(command, "@history", DatabaseSchemaInspector.HistoryTable);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
    }

    private static async Task CreateHistoryAsync(DbConnection connection, bool sqlite, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var sql = DatabaseSchemaInspector.HistoryCreateSql +
                  (sqlite ? "" : " ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_nopad_bin");
        await using var command = DatabaseSchemaInspector.CreateCommand(connection, transaction, sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertBaselineAsync(DbConnection connection, DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = DatabaseSchemaInspector.CreateCommand(connection, transaction,
            "INSERT INTO `RokatSchemaHistory` (`Version`, `State`, `AppliedAt`) VALUES (@version, 'applied', @time)");
        DatabaseSchemaInspector.AddParameter(command, "@version", BaselineVersion);
        DatabaseSchemaInspector.AddParameter(command, "@time", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string> AcquireMariaLockAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var nameCommand = DatabaseSchemaInspector.CreateCommand(connection, null, "SELECT DATABASE()");
        var databaseName = await nameCommand.ExecuteScalarAsync(cancellationToken) as string;
        if (string.IsNullOrEmpty(databaseName)) throw new InvalidOperationException("No database is selected.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(databaseName)));
        var name = "rokat-schema-" + hash[..48];
        await using var command = DatabaseSchemaInspector.CreateCommand(connection, null, "SELECT GET_LOCK(@name, 30)");
        DatabaseSchemaInspector.AddParameter(command, "@name", name);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is null or DBNull || Convert.ToInt32(result, CultureInfo.InvariantCulture) != 1)
            throw new InvalidOperationException("Another database initialization is in progress.");
        return name;
    }

    private static async Task ReleaseMariaLockAsync(DbConnection connection, string name)
    {
        if (connection.State != System.Data.ConnectionState.Open) return;
        try
        {
            await using var command = DatabaseSchemaInspector.CreateCommand(connection, null, "SELECT RELEASE_LOCK(@name)");
            DatabaseSchemaInspector.AddParameter(command, "@name", name);
            await command.ExecuteScalarAsync(CancellationToken.None);
        }
        catch (DbException)
        {
            // Closing the connection also releases the server-side lock.
        }
    }
}
