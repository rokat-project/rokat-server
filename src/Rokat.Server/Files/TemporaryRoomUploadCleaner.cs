using Rokat.Application.Files;
using Rokat.Server.Configuration;
using tusdotnet.Stores;

namespace Rokat.Server.Files;

/// <summary>Deletes the TUS staging resource owned by a closed temporary room.</summary>
public sealed class TemporaryRoomUploadCleaner(FileStorageOptions options) : ITemporaryRoomUploadCleaner
{
    public Task DeleteAsync(string tusId, CancellationToken cancellationToken = default)
    {
        return new TusDiskStore(Path.Combine(options.RootDirectory, "uploads")).DeleteFileAsync(tusId,
            cancellationToken);
    }
}
