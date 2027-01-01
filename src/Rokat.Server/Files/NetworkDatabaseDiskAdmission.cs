using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Network;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Files;

/// <summary>Checks free space on the SQLite volume used by Network profile writes.</summary>
public sealed class NetworkDatabaseDiskAdmission(
    RokatDbContext database,
    Func<string, StorageVolumeCapacity?>? volumeReader = null) : INetworkSpaceAdmission
{
    public async Task<bool> AllowsGrowthAsync(CancellationToken cancellationToken)
    {
        if (!database.Database.IsSqlite()) return true;

        var connection = database.Database.GetDbConnection();
        var options = new SqliteConnectionStringBuilder(connection.ConnectionString);
        if (options.Mode == SqliteOpenMode.Memory || options.DataSource == ":memory:") return true;
        // An open SQLite connection supplies the resolved file even when the configuration uses a file URI.
        var source = connection.DataSource;
        if (string.IsNullOrWhiteSpace(source) || source == ":memory:") return true;
        if (source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(source, UriKind.Absolute, out var file) || !file.IsFile) return true;
            source = file.LocalPath;
        }

        var databasePath = Path.GetFullPath(source);
        var databaseDirectory = Path.GetDirectoryName(databasePath);
        if (string.IsNullOrEmpty(databaseDirectory)) return true;
        var capacity = volumeReader is null
            ? StorageVolumeInfo.ReadDetailed(databaseDirectory).Capacity
            : volumeReader(databaseDirectory);
        if (capacity is not { TotalBytes: > 0 } || capacity.AvailableBytes < 0) return true;

        var minimum = await database.ServerSettings.AsNoTracking().Where(x => x.Id == 1)
            .Select(x => (int?)x.MinimumFreeDiskPercent).SingleOrDefaultAsync(cancellationToken) ?? 10;
        return !new DiskSpaceStatus(minimum, capacity.TotalBytes, capacity.AvailableBytes).UploadsBlocked;
    }
}
