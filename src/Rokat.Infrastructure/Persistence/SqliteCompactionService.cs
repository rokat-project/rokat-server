using Microsoft.Data.Sqlite;
using Rokat.Application.Operations;
using Rokat.Application.Persistence;
using Rokat.Infrastructure.Files;

namespace Rokat.Infrastructure.Persistence;

/// <summary>Compacts the current SQLite database only after draining application writers and checking workspace capacity.</summary>
public sealed class SqliteCompactionService(DatabaseOptions options, DatabaseMaintenanceGate gate)
{
    private static readonly object FailedPhaseKey = new();
    private static readonly object ProviderCodeKey = new();

    public bool IsSupported => options.Resolve().Provider == DatabaseProvider.Sqlite;

    public async Task CompactAsync(CancellationToken cancellationToken)
    {
        if (!IsSupported) throw new NotSupportedException("Compaction is available only for SQLite.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var phase = "WriterDrain";
        try
        {
            var maintenance = await gate.EnterMaintenanceAsync(timeout.Token);

            using var maintenanceLease = maintenance;
            phase = "CapacityCheckBeforeCheckpoint";
            var path = Path.GetFullPath(options.Resolve().SqlitePath);
            var capacity = StorageVolumeInfo.Read(Path.GetDirectoryName(path)!);
            var size = new FileInfo(path).Length;
            if (capacity is null || capacity.AvailableBytes < checked(size * 2))
                throw new DatabaseMaintenanceException("SQLiteCompactionInsufficientSpace",
                    capacity is null ? "CapacityUnknownBeforeCheckpoint" : "CapacityInsufficientBeforeCheckpoint");

            // Use a private, non-pooled maintenance connection: every application connection is now closed.
            phase = "ConnectionOpen";
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            await connection.OpenAsync(timeout.Token);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 300;
            phase = "WalCheckpointBeforeVacuum";
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
            {
                if (!await reader.ReadAsync(timeout.Token) || reader.GetInt32(0) != 0)
                    throw new DatabaseMaintenanceException("SQLiteCompactionBusy", phase);
            }

            // WAL may have increased the database since the first size estimate.
            phase = "CapacityCheckAfterCheckpoint";
            capacity = StorageVolumeInfo.Read(Path.GetDirectoryName(path)!);
            size = new FileInfo(path).Length;
            if (capacity is null || capacity.AvailableBytes < checked(size * 2))
                throw new DatabaseMaintenanceException("SQLiteCompactionInsufficientSpace",
                    capacity is null ? "CapacityUnknownAfterCheckpoint" : "CapacityInsufficientAfterCheckpoint");
            phase = "Vacuum";
            command.CommandText = "VACUUM";
            await command.ExecuteNonQueryAsync(timeout.Token);
            phase = "WalCheckpointAfterVacuum";
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            await command.ExecuteNonQueryAsync(timeout.Token);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            throw new DatabaseMaintenanceException("SQLiteCompactionBusy", phase,
                exception.SqliteExtendedErrorCode);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 13)
        {
            throw new DatabaseMaintenanceException("SQLiteCompactionInsufficientSpace", phase,
                exception.SqliteExtendedErrorCode);
        }
        catch (SqliteException exception)
        {
            exception.Data[FailedPhaseKey] = phase;
            exception.Data[ProviderCodeKey] = exception.SqliteExtendedErrorCode;
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DatabaseMaintenanceException("SQLiteCompactionBusy", phase);
        }
        catch (Exception exception) when (exception is not DatabaseMaintenanceException)
        {
            exception.Data[FailedPhaseKey] = phase;
            throw;
        }
    }

    public static (string? Phase, int? ProviderCode) ReadFailureDetails(Exception failure) =>
        failure is DatabaseMaintenanceException maintenance
            ? (maintenance.Phase, maintenance.ProviderCode)
            : (failure.Data[FailedPhaseKey] as string, failure.Data[ProviderCodeKey] as int?);
}
