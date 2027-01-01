using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Configuration;

namespace Rokat.Server.Files;

public sealed record DiskSpaceStatus(int MinimumFreePercent, long? TotalBytes, long? AvailableBytes,
    string? VolumeFailureCode = null)
{
    public bool UploadsBlocked => TotalBytes is > 0 && AvailableBytes is { } available &&
                                  available / (double)TotalBytes.Value * 100 < MinimumFreePercent;
}

/// <summary>Uses the current storage-volume threshold independently of the application file quota.</summary>
public sealed class DiskSpaceAdmission(
    RokatDbContext database,
    FileStorageOptions options,
    Func<string, StorageVolumeCapacity?>? volumeReader = null) : IFileUploadAdmission
{
    public async Task<DiskSpaceStatus> ReadAsync(CancellationToken cancellationToken = default)
    {
        var minimum = await database.ServerSettings.AsNoTracking().Where(x => x.Id == 1)
            .Select(x => (int?)x.MinimumFreeDiskPercent).SingleOrDefaultAsync(cancellationToken) ?? 10;
        var volume = volumeReader is null
            ? StorageVolumeInfo.ReadDetailed(options.RootDirectory)
            : new StorageVolumeReadResult(volumeReader(options.RootDirectory), null);
        if (volume.Capacity is null && volume.FailureCode is null)
            volume = volume with { FailureCode = "Unknown" };
        return new DiskSpaceStatus(minimum, volume.Capacity?.TotalBytes, volume.Capacity?.AvailableBytes,
            volume.FailureCode);
    }

    public async Task RequireNewUploadAsync(CancellationToken cancellationToken = default)
    {
        if ((await ReadAsync(cancellationToken)).UploadsBlocked)
            throw new TextChannelException(ApiErrorCodes.StorageDiskLow,
                "New uploads are paused because the server disk has insufficient free space.");
    }
}
